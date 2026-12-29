namespace Platform.API.Contracts.Admin;

public class UpdateCustomerModulesRequest
{
    public string[]? OriginalAllowedModules { get; set; }
    public string[] AllowedModules { get; set; } = [];
}
