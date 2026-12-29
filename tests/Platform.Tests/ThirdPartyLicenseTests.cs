using System.Text.Json;
using Xunit;

namespace Platform.Tests;

public class ThirdPartyLicenseTests
{
    [Fact]
    public void Every_library_of_the_API_has_its_license_text()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Platform.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var listed = File.ReadLines(Path.Combine(root.FullName, "platform-frontend/public/third-party-licenses.txt"))
            .Select(line => line.Split(" | ")[0]).ToHashSet();
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "src/Platform.API/obj/project.assets.json")));
        var shipped = assets.RootElement.GetProperty("targets").EnumerateObject().First().Value.EnumerateObject()
            .Where(package => package.Value.GetProperty("type").GetString() == "package"
                && package.Value.TryGetProperty("runtime", out var files) && files.EnumerateObject().Any(file => !file.Name.EndsWith("_._")))
            .Select(package => package.Name.Split('/')[0]).ToList();

        Assert.True(shipped.Count > 40);
        // Run python3 tools/licenses.py after adding a package.
        Assert.Empty(shipped.Where(name => !listed.Contains(name)));
    }
}
