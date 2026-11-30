using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Secrets;
using SwarmCore.Secrets.Apple;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SwarmCode.App.Platforms.macOS.Services;

/// <summary>Explicit operator provisioning. Private stdin → local account verification → encrypted profile vault.</summary>
internal static class MacAuthorizationCredentialInput
{
    public static async Task<int> RunAsync(SwarmCodeDataPaths paths, string keychainService)
    {
        byte[] bytes = new byte[16385];
        try
        {
            if (!Console.IsInputRedirected) return Fail();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var stream = Console.OpenStandardInput();
            var length = 0;
            while (length < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(length), deadline.Token);
                if (count == 0) break;
                length += count;
            }
            var password = new UTF8Encoding(false, true).GetString(bytes, 0, length);
            if (length == bytes.Length || password.Length is < 1 or > 4096 || password.Any(char.IsControl)) return Fail();
            // Exactly one supported account verification, without an authorization dialog or granting a right.
            if (!VerifyLocalPassword(password)) return Fail();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IOsKeyStore>(new MacKeychainKeyStore(NullLogger<MacKeychainKeyStore>.Instance, keychainService));
            services.AddSwarmCodeSecrets(paths);
            await using var provider = services.BuildServiceProvider();
            var vault = provider.GetRequiredService<ISecretVault>();
            var request = new SecretWriteRequest { Name = MacAuthorizationSecretSlots.VaultName, Value = password,
                Kind = SecretKinds.Password, Site = MacAuthorizationSecretSlots.LocalAccountSite, Username = Environment.UserName };
            // Atomic create only: never replace another writer's existing credential or metadata.
            await vault.TryCreateAsync(request, deadline.Token);
            var slots = new MacAuthorizationSecretSlots(vault);
            if (await slots.ResolveBoundAsync(MacAuthorizationSecretSlots.Slot, MacAuthorizationSecretSlots.Destination, deadline.Token) != password)
                return Fail();
            Console.WriteLine("Local account password verified; encrypted destination-bound credential verified.");
            return 0;
        }
        catch { return Fail(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static int Fail() { Console.Error.WriteLine("Local password provisioning failed; no existing credential was replaced."); return 1; }
    private const string OD = "/System/Library/Frameworks/OpenDirectory.framework/OpenDirectory";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(OD)] private static extern nint ODNodeCreateWithNodeType(nint allocator, nint session, uint type, out nint error);
    [DllImport(OD)] private static extern nint ODNodeCopyRecord(nint node, nint type, nint name, nint attributes, out nint error);
    [DllImport(OD)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ODRecordVerifyPassword(nint record, nint password, out nint error);
    [DllImport(CF)] private static extern void CFRelease(nint value);

    private static bool VerifyLocalPassword(string password)
    {
        var library = NativeLibrary.Load(OD);
        nint node = 0, record = 0, error = 0;
        try
        {
            var session = Marshal.ReadIntPtr(NativeLibrary.GetExport(library, "kODSessionDefault"));
            var users = Marshal.ReadIntPtr(NativeLibrary.GetExport(library, "kODRecordTypeUsers"));
            node = ODNodeCreateWithNodeType(0, session, 0x2201, out error);
            if (error != 0 || node == 0) return false;
            using var name = new NSString(Environment.UserName);
            record = ODNodeCopyRecord(node, users, name.Handle, 0, out error);
            if (error != 0 || record == 0) return false;
            using var secret = new NSString(password);
            return ODRecordVerifyPassword(record, secret.Handle, out error);
        }
        finally
        {
            if (error != 0) CFRelease(error);
            if (record != 0) CFRelease(record);
            if (node != 0) CFRelease(node);
            NativeLibrary.Free(library);
        }
    }
}
