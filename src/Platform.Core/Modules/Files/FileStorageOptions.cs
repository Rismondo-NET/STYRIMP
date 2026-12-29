namespace Platform.Core.Modules.Files;

public sealed class FileStorageOptions
{
    public const string DefaultRootPath = "/var/lib/styrimp/storage";

    public string RootPath { get; set; } = DefaultRootPath;
}
