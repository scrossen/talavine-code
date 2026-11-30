using System.Runtime.InteropServices;
using System.Text;
using SwarmCode.Hosting.Secrets;
using static SwarmCode.Hosting.Secrets.MacAuthorizationNativeRequest;

namespace SwarmCode.Hosting.Tests;

public class MacAuthorizationNativeRequestTests
{
    private sealed class Api(Guid challenge) : IApi
    {
        public int CreateStatus, CopyStatus, Copies, Frees, ItemFrees;
        public string GrantedName = Right;
        public uint GrantedFlags;
        public bool EmptyGrant, ThrowOnCopy;
        private ItemBuffer? grant;
        public int Create(out nint authorization) { authorization = CreateStatus == 0 ? 123 : 0; return CreateStatus; }
        public int CopyRights(nint authorization, ref ItemSet rights, ref ItemSet environment, uint flags, out nint granted)
        {
            Copies++; granted = 0;
            Assert.Equal((nint)123, authorization);
            Assert.Equal(11u, flags); // InteractionAllowed | ExtendRights | DestroyRights; no preauthorization.
            Assert.Equal(1u, rights.Count); Assert.Equal(1u, environment.Count);
            var right = Marshal.PtrToStructure<Item>(rights.Items);
            Assert.Equal(Right, Marshal.PtrToStringUTF8(right.Name));
            Assert.Equal((nuint)0, right.ValueLength); Assert.Equal((nint)0, right.Value); Assert.Equal(0u, right.Flags);
            var prompt = Marshal.PtrToStructure<Item>(environment.Items);
            Assert.Equal("prompt", Marshal.PtrToStringUTF8(prompt.Name));
            Assert.Equal(MacAuthorizationProbeCommand.Marker(challenge), Marshal.PtrToStringUTF8(prompt.Value));
            Assert.Equal((nuint)Encoding.UTF8.GetByteCount(MacAuthorizationProbeCommand.Marker(challenge)), prompt.ValueLength);
            Assert.Equal(0u, prompt.Flags); // Only prompt data: no username/password/shared credential environment.
            if (ThrowOnCopy) throw new InvalidOperationException("synthetic failure");
            if (CopyStatus != 0 || EmptyGrant) return CopyStatus;
            grant = new ItemBuffer(GrantedName, null);
            var item = Marshal.PtrToStructure<Item>(grant.Set.Items); item.Flags = GrantedFlags;
            Marshal.StructureToPtr(item, grant.Set.Items, false);
            granted = Marshal.AllocHGlobal(Marshal.SizeOf<ItemSet>());
            Marshal.StructureToPtr(grant.Set, granted, false);
            return 0;
        }
        public void FreeItems(nint granted) { ItemFrees++; Marshal.FreeHGlobal(granted); grant!.Dispose(); }
        public void Free(nint authorization) { Assert.Equal((nint)123, authorization); Frees++; }
    }

    [Fact]
    public void Success_requires_the_exact_granted_right_and_frees_native_resources()
    {
        var id = Guid.NewGuid(); var api = new Api(id);
        Assert.Equal(new MacAuthorizationNativeResult(true, 0), Run(id, api));
        Assert.Equal(1, api.Copies); Assert.Equal(1, api.ItemFrees); Assert.Equal(1, api.Frees);
    }
    [Theory]
    [InlineData("different.right", 0u)]
    [InlineData("system.privilege.admin", 1u)]
    public void Wrong_or_only_preauthorized_right_does_not_pass(string name, uint flags)
    {
        var id = Guid.NewGuid(); var api = new Api(id) { GrantedName = name, GrantedFlags = flags };
        Assert.Equal(new MacAuthorizationNativeResult(false, -60001), Run(id, api));
        Assert.Equal(1, api.ItemFrees); Assert.Equal(1, api.Frees);
    }
    [Fact]
    public void Success_without_a_granted_right_is_not_accepted()
    {
        var id = Guid.NewGuid(); var api = new Api(id) { EmptyGrant = true };
        Assert.Equal(new MacAuthorizationNativeResult(false, -60001), Run(id, api));
        Assert.Equal(0, api.ItemFrees); Assert.Equal(1, api.Frees);
    }
    [Theory]
    [InlineData(-60006)]
    [InlineData(-60005)]
    public void Cancellation_and_denial_preserve_status_and_release_reference(int status)
    {
        var id = Guid.NewGuid(); var api = new Api(id) { CopyStatus = status };
        Assert.Equal(new MacAuthorizationNativeResult(false, status), Run(id, api));
        Assert.Equal(1, api.Frees); Assert.Equal(0, api.ItemFrees);
    }
    [Fact]
    public void Failed_creation_never_requests_rights()
    {
        var id = Guid.NewGuid(); var api = new Api(id) { CreateStatus = -60008 };
        Assert.Equal(new MacAuthorizationNativeResult(false, -60008), Run(id, api));
        Assert.Equal(0, api.Copies); Assert.Equal(0, api.Frees);
    }
    [Fact]
    public void Native_exception_still_frees_owned_authorization_reference()
    {
        var id = Guid.NewGuid(); var api = new Api(id) { ThrowOnCopy = true };
        Assert.Throws<InvalidOperationException>(() => Run(id, api)); Assert.Equal(1, api.Frees);
    }
    [Fact]
    public void Installed_macos_api_symbols_and_abi_match_sdk_without_requesting_authorization()
    {
        if (OperatingSystem.IsMacOS()) Assert.True(VerifyInteropContract());
    }
}
