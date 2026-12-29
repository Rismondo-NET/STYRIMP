namespace Platform.API.Contracts.Admin;

public class CreateCustomerRequest
{
    public bool LicenseBilling { get; set; }
    public bool AzureBilling { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
}