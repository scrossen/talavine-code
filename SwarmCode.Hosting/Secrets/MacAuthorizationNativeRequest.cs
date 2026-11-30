using System.Runtime.InteropServices;
using System.Text;

namespace SwarmCode.Hosting.Secrets;

public sealed record MacAuthorizationNativeResult(bool Granted, int Status);

/// <summary>
/// Requests and verifies one transient administrator authorization through Security.framework.
/// Runs only in the signed app's dedicated child mode, so timeout/cancellation can terminate the owned request.
/// Never runs an elevated command, exports a capability, supplies credentials, or changes authorization rules.
/// </summary>
public static class MacAuthorizationNativeRequest
{
    internal const string Right = "system.privilege.admin";
    // Authorization.h: InteractionAllowed | ExtendRights | DestroyRights. No PartialRights or PreAuthorize.
    internal const uint RequestFlags = 1u | 2u | 8u;

    /// <summary>Checks SDK ABI and symbol availability without requesting any rights or opening a prompt.</summary>
    public static bool VerifyInteropContract()
    {
        if (!OperatingSystem.IsMacOS() || IntPtr.Size != 8
            || Marshal.SizeOf<Item>() != 32 || Marshal.SizeOf<ItemSet>() != 16
            || Marshal.OffsetOf<Item>(nameof(Item.ValueLength)) != 8
            || Marshal.OffsetOf<Item>(nameof(Item.Value)) != 16
            || Marshal.OffsetOf<Item>(nameof(Item.Flags)) != 24
            || Marshal.OffsetOf<ItemSet>(nameof(ItemSet.Items)) != 8) return false;
        if (!NativeLibrary.TryLoad("/System/Library/Frameworks/Security.framework/Security", out var library)) return false;
        try { return new[] { "AuthorizationCreate", "AuthorizationCopyRights", "AuthorizationFree", "AuthorizationFreeItemSet" }
            .All(symbol => NativeLibrary.TryGetExport(library, symbol, out _)); }
        finally { NativeLibrary.Free(library); }
    }

    public static MacAuthorizationNativeResult Run(Guid challenge)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        return Run(challenge, new NativeApi());
    }

    internal static MacAuthorizationNativeResult Run(Guid challenge, IApi api)
    {
        nint authorization = 0, granted = 0;
        using var right = new ItemBuffer(Right, null);
        using var prompt = new ItemBuffer("prompt", MacAuthorizationProbeCommand.Marker(challenge));
        try
        {
            var status = api.Create(out authorization);
            if (status != 0) return new(false, status);
            if (authorization == 0) return new(false, -60002);
            var rights = right.Set; var environment = prompt.Set;
            status = api.CopyRights(authorization, ref rights, ref environment, RequestFlags, out granted);
            if (status != 0) return new(false, status);
            if (granted == 0) return new(false, -60001);
            var set = Marshal.PtrToStructure<ItemSet>(granted);
            if (set.Count != 1 || set.Items == 0) return new(false, -60001);
            var item = Marshal.PtrToStructure<Item>(set.Items);
            return item.Flags == 0 && Marshal.PtrToStringUTF8(item.Name) == Right
                ? new(true, 0) : new(false, -60001);
        }
        finally
        {
            try { if (granted != 0) api.FreeItems(granted); }
            finally { if (authorization != 0) api.Free(authorization); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Item { public nint Name; public nuint ValueLength; public nint Value; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ItemSet { public uint Count; public nint Items; }

    internal sealed class ItemBuffer : IDisposable
    {
        private nint name, value, item;
        public ItemSet Set => new() { Count = 1, Items = item };
        public ItemBuffer(string itemName, string? itemValue)
        {
            try
            {
                name = Marshal.StringToCoTaskMemUTF8(itemName);
                if (itemValue is not null) value = Marshal.StringToCoTaskMemUTF8(itemValue);
                item = Marshal.AllocHGlobal(Marshal.SizeOf<Item>());
                Marshal.StructureToPtr(new Item { Name = name, Value = value,
                    ValueLength = itemValue is null ? 0 : (nuint)Encoding.UTF8.GetByteCount(itemValue) }, item, false);
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            if (item != 0) { Marshal.FreeHGlobal(item); item = 0; }
            if (value != 0) { Marshal.FreeCoTaskMem(value); value = 0; }
            if (name != 0) { Marshal.FreeCoTaskMem(name); name = 0; }
        }
    }

    internal interface IApi
    {
        int Create(out nint authorization);
        int CopyRights(nint authorization, ref ItemSet rights, ref ItemSet environment, uint flags, out nint granted);
        void FreeItems(nint granted);
        void Free(nint authorization);
    }

    private sealed class NativeApi : IApi
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        public int Create(out nint authorization) => AuthorizationCreate(0, 0, 0, out authorization);
        public int CopyRights(nint authorization, ref ItemSet rights, ref ItemSet environment, uint flags, out nint granted)
            => AuthorizationCopyRights(authorization, ref rights, ref environment, flags, out granted);
        public void FreeItems(nint granted) => AuthorizationFreeItemSet(granted);
        // CopyRights destroys only newly obtained rights; freeing this reference does not clear other apps' caches.
        public void Free(nint authorization) => AuthorizationFree(authorization, 0);
        [DllImport(Security)] private static extern int AuthorizationCreate(nint rights, nint environment, uint flags, out nint authorization);
        [DllImport(Security)] private static extern int AuthorizationCopyRights(nint authorization, ref ItemSet rights, ref ItemSet environment, uint flags, out nint granted);
        [DllImport(Security)] private static extern int AuthorizationFreeItemSet(nint items);
        [DllImport(Security)] private static extern int AuthorizationFree(nint authorization, uint flags);
    }
}
