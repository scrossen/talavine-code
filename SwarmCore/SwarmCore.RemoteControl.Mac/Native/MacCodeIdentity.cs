using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SwarmCore.RemoteControl.Mac.Native;

/// <summary>Checks the running guest, not an on-disk filename or a window's claimed application name.</summary>
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("maccatalyst")]
internal static partial class MacCodeIdentity
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    [LibraryImport(Security)] private static partial int SecRequirementCreateWithString(nint text, uint flags, out nint requirement);
    [LibraryImport(Security)] private static partial int SecCodeCopyGuestWithAttributes(nint host, nint attributes, uint flags, out nint code);
    [LibraryImport(Security)] private static partial int SecCodeCheckValidity(nint code, uint flags, nint requirement);
    [LibraryImport(Security)] private static partial int SecCodeCopySelf(uint flags, out nint code);
    [LibraryImport(Security)] private static partial int SecCodeCopyDesignatedRequirement(nint code, uint flags, out nint requirement);
    [LibraryImport(Security)] private static partial int SecRequirementCopyString(nint requirement, uint flags, out nint text);
    [LibraryImport(MacLibraries.CoreFoundation)] private static partial nint CFNumberCreate(nint allocator, nint type, ref long value);
    private static readonly Lazy<nint> PidKey = new(() => Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(Security), "kSecGuestAttributePid")));

    public static DesktopSecretRequirement CurrentRequirement()
    {
        var status = SecCodeCopySelf(0, out var code);
        using var ownedCode = new CfRef(code);
        if (status != 0) throw new InvalidOperationException("Current code identity is unavailable.");
        status = SecCodeCopyDesignatedRequirement(code, 0, out var requirement);
        using var ownedRequirement = new CfRef(requirement);
        if (status != 0) throw new InvalidOperationException("Current signing requirement is unavailable.");
        status = SecRequirementCopyString(requirement, 0, out var text);
        using var ownedText = new CfRef(text);
        return status == 0 && Cf.ToStringOrNull(text) is { Length: > 0 } expression
            ? new(expression) : throw new InvalidOperationException("Current signing requirement is unreadable.");
    }

    public static bool Matches(int pid, string expression)
    {
        if (pid <= 0 || string.IsNullOrWhiteSpace(expression)) return false;
        long processId = pid;
        using var number = new CfRef(CFNumberCreate(0, CF.kCFNumberSInt64Type, ref processId));
        using var attributes = new CfRef(Cf.CreateDictionary(PidKey.Value, number.Value));
        using var text = new CfRef(Cf.CreateString(expression));
        var requirementStatus = SecRequirementCreateWithString(text.Value, 0, out var requirement);
        using var ownedRequirement = new CfRef(requirement);
        if (requirementStatus != 0) return false;
        var guestStatus = SecCodeCopyGuestWithAttributes(0, attributes.Value, 0, out var code);
        using var ownedCode = new CfRef(code);
        return guestStatus == 0 && SecCodeCheckValidity(code, 0, requirement) == 0;
    }
}
