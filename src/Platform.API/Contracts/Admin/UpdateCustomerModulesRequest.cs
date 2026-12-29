namespace Platform.API.Contracts.Admin;

public class UpdateCustomerModulesRequest
{
    public string[] AllowedModules { get; set; } = [];
}
