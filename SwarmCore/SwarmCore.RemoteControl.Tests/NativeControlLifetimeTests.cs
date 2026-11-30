using SwarmCore.RemoteControl.Windows;

namespace SwarmCore.RemoteControl.Tests;

public sealed class NativeControlLifetimeTests
{
    private sealed record NativeElement(string LookupKey, string NativeObject, string Window)
    {
        public bool Alive { get; set; } = true;
        public NativeElement? Parent { get; set; }
    }

    private static bool SameLive(NativeElement old, NativeElement current) => old.Alive && current.Alive
        && old.NativeObject == current.NativeObject && old.Window == current.Window;

    [Fact]
    public void Fresh_proxy_for_the_same_live_native_object_preserves_the_binding()
    {
        var original = NativeControlLifetime<NativeElement>.Observe(new("runtime-id", "object-a", "window-a"), null, SameLive);
        var freshWalk = NativeControlLifetime<NativeElement>.Observe(new("runtime-id", "object-a", "window-a"), original, SameLive);
        Assert.Equal(original.InstanceId, freshWalk.InstanceId);
        Assert.NotSame(original.Element, freshWalk.Element);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reused_lookup_id_never_keeps_a_dead_or_different_native_objects_token(bool dead)
    {
        var old = new NativeElement("same-runtime-id", "object-a", "window-a");
        var original = NativeControlLifetime<NativeElement>.Observe(old, null, SameLive);
        if (dead) old.Alive = false;
        var replacement = new NativeElement("same-runtime-id", dead ? "object-a" : "object-b", "window-a");
        var rebound = NativeControlLifetime<NativeElement>.Observe(replacement, original, SameLive);
        Assert.NotEqual(original.InstanceId, rebound.InstanceId);
        Assert.Same(replacement, rebound.Element);
        Assert.Equal(rebound.InstanceId, NativeControlLifetime<NativeElement>.Observe(
            new("same-runtime-id", replacement.NativeObject, "window-a"), rebound, SameLive).InstanceId);
    }

    [Fact]
    public void Native_equality_failure_does_not_manufacture_a_proof()
    {
        var original = NativeControlLifetime<NativeElement>.Observe(new("id", "object", "window"), null, SameLive);
        Assert.Throws<TimeoutException>(() => NativeControlLifetime<NativeElement>.Observe(
            new("id", "object", "window"), original, (_, _) => throw new TimeoutException("Fixture native read failed.")));
    }

    [Fact]
    public void Cached_location_cannot_override_actual_reparenting_to_a_different_window()
    {
        var expectedRoot = new NativeElement("root-a", "window-a", "a");
        var otherRoot = new NativeElement("root-b", "window-b", "b");
        var target = new NativeElement("unchanged-runtime-id", "same-object", "cached-a") { Parent = expectedRoot };
        Assert.True(NativeControlAncestry.Reaches(target, expectedRoot, x => x.Parent, (a, b) => a.NativeObject == b.NativeObject));
        target.Parent = otherRoot;
        Assert.False(NativeControlAncestry.Reaches(target, expectedRoot, x => x.Parent, (a, b) => a.NativeObject == b.NativeObject));
        Assert.True(NativeControlAncestry.Reaches(target, otherRoot, x => x.Parent, (a, b) => a.NativeObject == b.NativeObject));
    }

    [Fact]
    public void Cyclic_or_unprovable_native_ancestry_stops_after_bounded_reads()
    {
        var root = new NativeElement("same-label", "root", "a");
        var target = new NativeElement("same-label", "other-object", "a");
        target.Parent = target;
        var reads = 0;
        Assert.False(NativeControlAncestry.Reaches(target, root, x => { reads++; return x.Parent; }, (a, b) => a.NativeObject == b.NativeObject));
        Assert.Equal(64, reads);
    }
}
