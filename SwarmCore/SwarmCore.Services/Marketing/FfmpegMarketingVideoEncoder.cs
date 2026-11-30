using System.Diagnostics;
using SwarmCore.Agent.Marketing;

namespace SwarmCore.Services.Marketing;

/// <summary>Explicitly configured encoder for CLI and hosts without a native media implementation.</summary>
public sealed class FfmpegMarketingVideoEncoder(string ffmpegPath) : IMarketingVideoEncoder
{
    public async Task<byte[]> EncodeAsync(byte[][] pngFrames, int width, int height, int secondsPerScene, CancellationToken cancellationToken = default)
    {
        MarketingVideoEncodingPolicy.Validate(pngFrames, width, height, secondsPerScene);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(ffmpegPath) || !File.Exists(ffmpegPath))
            throw new InvalidOperationException("The configured video encoder is unavailable. Check its executable path.");
        string? root = null;
        try
        {
            root = Directory.CreateTempSubdirectory("talavine-marketing-video-").FullName;
            for (var i = 0; i < pngFrames.Length; i++) await File.WriteAllBytesAsync(Path.Combine(root, $"frame-{i:00}.png"), pngFrames[i], cancellationToken).ConfigureAwait(false);
            var output = Path.Combine(root, "creative.mp4");
            var info = new ProcessStartInfo(ffmpegPath) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = root };
            foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-framerate", "1/4", "-i",
                Path.Combine(root, "frame-%02d.png"), "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-r", "30",
                "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-t", (pngFrames.Length * secondsPerScene).ToString(System.Globalization.CultureInfo.InvariantCulture), output })
                info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("The video encoder could not start.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); throw; }
            await error.ConfigureAwait(false); await stdout.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(output)) throw new InvalidOperationException("Video creation failed. Your source copy is retained; retry after checking the encoder.");
            if (new FileInfo(output).Length > MarketingCampaignPolicy.MaximumAssetBytes) throw new InvalidOperationException("The video is too large. Use fewer scenes.");
            return await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally { if (root is not null && Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
