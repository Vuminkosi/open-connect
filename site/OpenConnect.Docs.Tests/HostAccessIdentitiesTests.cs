using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class HostAccessIdentitiesTests
{
    [Fact]
    public void ReservedIdentitiesAreDistinctCanonicalAndNonEmpty()
    {
        HostAccessIdentities.AssertReserved();
        Assert.NotEqual(Guid.Empty, HostAccessIdentities.PlatformTenantId);
        Assert.NotEqual(Guid.Empty, HostAccessIdentities.AssistantApplicationId);
        Assert.NotEqual(HostAccessIdentities.PlatformTenantId, HostAccessIdentities.AssistantApplicationId);
        Assert.Equal("urn:openconnect:host", HostAccessIdentities.HostPrincipalIssuer);
        Assert.Equal(26, HostAccessIdentities.HostPrincipalId.Length);
    }

    [Fact]
    public void ReservedTenantNeverCollidesWithCustomerIdentity()
    {
        // Reserved constants are fixed and live in a namespace disjoint from random
        // customer GUIDs; a customer tenant/application uses Guid.NewGuid().
        for (var i = 0; i < 32; i++)
        {
            var customer = Guid.NewGuid();
            Assert.NotEqual(HostAccessIdentities.PlatformTenantId, customer);
            Assert.NotEqual(HostAccessIdentities.AssistantApplicationId, customer);
        }
        Assert.Equal(Guid.Parse("7f000000-0000-0000-0000-000000000001"), HostAccessIdentities.PlatformTenantId);
        Assert.Equal(Guid.Parse("7f000000-0000-0000-0000-000000000002"), HostAccessIdentities.AssistantApplicationId);
    }

    [Fact]
    public void ReservedGuidsLiveOutsideTheRandomV4Namespace()
    {
        // The reserved constants are pinned to a fixed 0x7f... namespace whose RFC 4122
        // version nibble is 0, not 4. Guid.NewGuid() always emits a version-4 GUID, so a
        // customer identity can never collide with a reserved host identity by construction.
        var tenant = HostAccessIdentities.PlatformTenantId.ToString("N");
        var application = HostAccessIdentities.AssistantApplicationId.ToString("N");
        Assert.StartsWith("7f0000000000", tenant, StringComparison.Ordinal);
        Assert.StartsWith("7f0000000000", application, StringComparison.Ordinal);
        Assert.Equal('0', tenant[12]);
        Assert.Equal('0', application[12]);
        for (var i = 0; i < 256; i++)
        {
            var customer = Guid.NewGuid();
            Assert.NotEqual(HostAccessIdentities.PlatformTenantId, customer);
            Assert.NotEqual(HostAccessIdentities.AssistantApplicationId, customer);
        }
    }

    [Fact]
    public void HostSubjectUsesReservedIssuerAndPrincipal()
    {
        var subject = HostAccessIdentities.HostSubject;
        Assert.Equal(HostAccessIdentities.HostPrincipalIssuer, subject.Issuer);
        Assert.Equal(HostAccessIdentities.HostPrincipalId, subject.SubjectId);
    }
}
