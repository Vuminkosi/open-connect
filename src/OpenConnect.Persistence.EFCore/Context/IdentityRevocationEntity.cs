namespace OpenConnect.Persistence.EFCore.Context;

internal sealed class IdentityRevocationEntity
{
    public Guid TenantId { get; set; }
    public string ApplicationId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Id { get; set; } = null!;
}
