using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class MessagingReplayCursorTests
{
    [Fact]
    public void Composite_cursor_survives_recreation_and_is_bound_to_identity_and_application()
    {
        var key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var first = Ulid.NewUlid().ToString();
        var second = Ulid.NewUlid().ToString();
        var positions = new Dictionary<string, long> { [first] = 1, [second] = 1 };
        var token = new MessagingReplayCursorCodec(key).Encode(tenant, "app", principal, device, positions);
        var restarted = new MessagingReplayCursorCodec(key);
        Assert.True(restarted.TryDecode(token, tenant, "app", principal, device, out var result));
        Assert.Equal(1, result[first]);
        Assert.Equal(1, result[second]);
        Assert.False(restarted.TryDecode(token, new TenantId(Ulid.NewUlid()), "app", principal, device, out _));
        Assert.False(restarted.TryDecode(token, tenant, "other", principal, device, out _));
        Assert.False(restarted.TryDecode(token, tenant, "app", new PrincipalId(Ulid.NewUlid()), device, out _));
        Assert.False(restarted.TryDecode(token, tenant, "app", principal, new DeviceId(Ulid.NewUlid()), out _));
        Assert.False(new MessagingReplayCursorCodec(new byte[32]).TryDecode(token, tenant, "app", principal, device, out _));
        Assert.False(restarted.TryDecode(token + "x", tenant, "app", principal, device, out _));
    }

    [Fact]
    public void Composite_cursor_key_rotation_accepts_only_retained_key_identifiers()
    {
        var oldKey = Enumerable.Repeat((byte)1, 32).ToArray();
        var newKey = Enumerable.Repeat((byte)2, 32).ToArray();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var old = new MessagingReplayCursorCodec("old", oldKey, new Dictionary<string, byte[]>());
        var oldCursor = old.Encode(tenant, "app", principal, null, new Dictionary<string, long>());
        var rotated = new MessagingReplayCursorCodec("new", newKey, new Dictionary<string, byte[]> { ["old"] = oldKey });
        Assert.True(rotated.TryDecode(oldCursor, tenant, "app", principal, null, out _));
        var newCursor = rotated.Encode(tenant, "app", principal, null, new Dictionary<string, long>());
        Assert.StartsWith("new.", newCursor);
        Assert.False(old.TryDecode(newCursor, tenant, "app", principal, null, out _));
        Assert.False(rotated.TryDecode(oldCursor.Replace("old.", "new."), tenant, "app", principal, null, out _));
        Assert.Throws<ArgumentException>(() => new MessagingReplayCursorCodec("new", newKey, new Dictionary<string, byte[]> { ["new"] = oldKey }));
    }

    [Fact]
    public void Composite_cursor_rejects_unbounded_or_invalid_positions_and_missing_key()
    {
        Assert.Throws<ArgumentException>(() => new MessagingReplayCursorCodec([]));
        var codec = new MessagingReplayCursorCodec(new byte[32]);
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        Assert.Throws<ArgumentException>(() => codec.Encode(tenant, "app", principal, null, new Dictionary<string, long> { ["bad"] = 1 }));
        Assert.Throws<ArgumentException>(() => codec.Encode(tenant, "app", principal, null, new Dictionary<string, long> { [Ulid.NewUlid().ToString()] = -1 }));
        var oversized = Enumerable.Range(0, 101).ToDictionary(_ => Ulid.NewUlid().ToString(), _ => 0L);
        Assert.Throws<ArgumentException>(() => codec.Encode(tenant, "app", principal, null, oversized));
    }
}
