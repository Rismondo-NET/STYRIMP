namespace Platform.Core.Modules.Files;

public interface IObjectStorageService
{
    Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default);
}
