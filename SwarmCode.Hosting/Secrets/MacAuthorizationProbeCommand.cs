using System.Diagnostics;
using System.Globalization;
using SwarmCore.RemoteControl.Agent;

namespace SwarmCode.Hosting.Secrets;

/// <summary>Fixed signed-app authorization mode and value-free completion protocol; no script or credential parameters.</summary>
public static class MacAuthorizationProbeCommand
{
    public static string Marker(Guid challenge) => "Talavine authorization test " + challenge.ToString("N");

    public const string Mode = "--native-authorization-test";
    public static ProcessStartInfo CreateStartInfo(Guid challenge, string appExecutable)
    {
        if (!Path.IsPathFullyQualified(appExecutable)) throw new ArgumentException("An absolute application executable is required.", nameof(appExecutable));
        var start = new ProcessStartInfo(appExecutable)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(Mode);
        start.ArgumentList.Add(challenge.ToString("N"));
        return start;
    }

    public static int RunNativeMode(string challenge)
    {
        if (!Guid.TryParseExact(challenge, "N", out var id)) return 2;
        MacAuthorizationNativeResult result;
        try { result = MacAuthorizationNativeRequest.Run(id); }
        catch { result = new(false, -60008); }
        Console.WriteLine(result.Granted ? "TALAVINE_AUTH_GRANTED:1" : "TALAVINE_AUTH_ERROR:" + result.Status.ToString(CultureInfo.InvariantCulture));
        return 0;
    }

    // The password is delivered only by the destination-bound desktop slot. Raw stdout/stderr never become UI text.
    public static AuthorizationProbeCompletion ParseCompletion(int exitCode, string output)
    {
        var value = output.Trim();
        if (exitCode == 0 && value == "TALAVINE_AUTH_GRANTED:1") return new(true, exitCode);
        const string prefix = "TALAVINE_AUTH_ERROR:";
        int? error = value.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(value.AsSpan(prefix.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)
            ? code : null;
        return new(false, exitCode, error);
    }
}
