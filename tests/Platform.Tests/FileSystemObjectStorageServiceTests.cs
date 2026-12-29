using System.Text;
using Microsoft.Extensions.Options;
using Platform.Core.Modules.Files;

namespace Platform.Tests;

public sealed class FileSystemObjectStorageServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "styrimp-storage-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystemObjectStorageService _storage;

    public FileSystemObjectStorageServiceTests()
    {
        _storage = new FileSystemObjectStorageService(Options.Create(new FileStorageOptions { RootPath = _root }));
    }

    [Fact]
    public async Task Round_trips_content_under_the_root()
    {
        const string key = "uploads/7f3c/autopilot/batch-1/devices.csv";

        await _storage.UploadAsync(key, new MemoryStream(Encoding.UTF8.GetBytes("Hardware Hash\nHASH-1\n")), "text/csv", TestContext.Current.CancellationToken);
        await using var stream = await _storage.OpenReadAsync(key, TestContext.Current.CancellationToken);

        Assert.Equal("Hardware Hash\nHASH-1\n", new StreamReader(stream).ReadToEnd());
        Assert.True(File.Exists(Path.Combine(_root, "uploads", "7f3c", "autopilot", "batch-1", "devices.csv")));
    }

    [Fact]
    public async Task Overwrites_existing_object()
    {
        await _storage.UploadAsync("a/file.csv", new MemoryStream([1]), "text/csv", TestContext.Current.CancellationToken);
        await _storage.UploadAsync("a/file.csv", new MemoryStream([2, 3]), "text/csv", TestContext.Current.CancellationToken);

        await using var stream = await _storage.OpenReadAsync("a/file.csv", TestContext.Current.CancellationToken);
        Assert.Equal(2, stream.Length);
    }

    [Theory]
    [InlineData("../outside.csv")]
    [InlineData("uploads/../../outside.csv")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    public async Task Rejects_keys_that_leave_the_root(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _storage.UploadAsync(key, new MemoryStream([1]), "text/csv", TestContext.Current.CancellationToken));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
