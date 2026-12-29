using Microsoft.Extensions.Options;

namespace Platform.Core.Modules.Files;

public sealed class FileSystemObjectStorageService : IObjectStorageService
{
    private readonly string _rootPath;

    public FileSystemObjectStorageService(IOptions<FileStorageOptions> options)
    {
        var rootPath = options.Value.RootPath;
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new InvalidOperationException("Storage:RootPath is required.");
        }

        _rootPath = Path.GetFullPath(rootPath);
    }

    public async Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(objectKey);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        content.Position = 0;
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(file, cancellationToken);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new FileStream(ResolvePath(objectKey), FileMode.Open,
            FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true));
    }

    private string ResolvePath(string objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || Path.IsPathRooted(objectKey))
        {
            throw new ArgumentException("Object key must be a relative path.", nameof(objectKey));
        }

        var segments = objectKey.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment => segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new ArgumentException("Object key contains an invalid path segment.", nameof(objectKey));
        }

        var fullPath = Path.GetFullPath(Path.Combine([_rootPath, .. segments]));
        var rootWithSeparator = _rootPath.EndsWith(Path.DirectorySeparatorChar) ? _rootPath : _rootPath + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException("Object key resolves outside the storage root.", nameof(objectKey));
        }

        return fullPath;
    }
}
