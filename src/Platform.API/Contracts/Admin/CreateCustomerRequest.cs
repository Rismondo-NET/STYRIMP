namespace Platform.API.Contracts.Admin;

public class CreateCustomerRequest
{
    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
}