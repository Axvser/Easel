using System.IO;
namespace Gallery;

/// <summary>Extracts the embedded demo media into a per-user cache folder once, then returns its path.</summary>
internal static class MediaAssets
{
    private const string FolderName = "EaselGalleryMedia";

    private static readonly object Gate = new();
    private static readonly string[] FallbackFolders = BuildFallbackFolders();
    private static string? _folder;

    /// <summary>Returns a local file for an embedded media resource such as <c>aurora-drift.mp4</c>.</summary>
    /// <param name="fileName">The file name under <c>Assets/Media</c>.</param>
    public static string Resolve(string fileName)
    {
        lock (Gate)
        {
            Exception? last = null;
            foreach (var folder in Candidates())
            {
                try
                {
                    var path = Extract(folder, fileName);
                    _folder = folder;
                    return path;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
                {
                    last = ex;
                }
            }

            throw new IOException($"Could not extract embedded media '{fileName}' into a writable folder.", last);
        }
    }

    // 临时目录可能被安全策略或遗留 ACL 拒绝；用户配置目录属于当前用户；受限令牌下两者都写不进时，
    // 退回程序目录（仅演示工程会落到这里）。
    private static IEnumerable<string> Candidates()
    {
        if (_folder is { } cached)
        {
            yield return cached;
        }

        foreach (var folder in FallbackFolders)
        {
            if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
            {
                yield return folder;
            }
        }
    }

    private static string[] BuildFallbackFolders()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folders = new List<string> { Path.Combine(Path.GetTempPath(), FolderName) };
        if (!string.IsNullOrEmpty(local))
        {
            folders.Add(Path.Combine(local, FolderName));
        }

        folders.Add(Path.Combine(AppContext.BaseDirectory, FolderName));
        return [.. folders];
    }

    private static string Extract(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        var expected = ResourceLength(fileName);
        if (IsComplete(path, expected))
        {
            return path;
        }

        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var source = OpenResource(fileName))
            using (var target = File.Create(temporary))
            {
                source.CopyTo(target);
            }

            try
            {
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException) when (IsComplete(path, expected))
            {
                // 另一个实例刚写好同一份文件，或它正被播放占用；用现成的那份。
            }
        }
        finally
        {
            TryDelete(temporary);
        }

        return path;
    }

    private static bool IsComplete(string path, long expectedLength)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && (expectedLength < 0 ? info.Length > 0 : info.Length == expectedLength);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static long ResourceLength(string fileName)
    {
        using var source = OpenResource(fileName);
        return source.CanSeek ? source.Length : -1;
    }

    private static Stream OpenResource(string fileName)
        => typeof(MediaAssets).Assembly.GetManifestResourceStream($"Gallery.Assets.Media.{fileName}")
           ?? throw new InvalidOperationException($"Embedded media 'Gallery.Assets.Media.{fileName}' was not found.");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
