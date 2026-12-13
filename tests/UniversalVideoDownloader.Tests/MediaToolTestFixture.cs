using System.Security.Cryptography;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Evaluates, locates, and provisions verified <c>ffmpeg.exe</c> + <c>ffprobe.exe</c> binaries for
/// media integration tests. Ensures missing prerequisites are ALWAYS explicitly reported as
/// <c>Skipped</c> (optional lane) or <c>Failed</c> (mandatory media lane) — never silently counted as
/// <c>Passed</c> via early return (BUG-035).
/// </summary>
public static class VerifiedMediaToolsHelper
{
    public const string ToolsDirEnvVar = "DOWN2U_TEST_TOOLS_DIR";
    public const string RequireMediaToolsEnvVar = "DOWN2U_TEST_REQUIRE_MEDIA_TOOLS";
    public const string SimulateMissingToolsEnvVar = "DOWN2U_TEST_SIMULATE_MISSING_TOOLS";

    public sealed record MediaPrerequisiteEvaluation(
        bool IsReady,
        string? FfmpegPath,
        string? FfprobePath,
        bool RequireMandatory,
        string? SkipReason,
        string? FailureReason);

    public static MediaPrerequisiteEvaluation Evaluate(
        string? toolsDirOverride = null,
        bool? requireMandatoryOverride = null,
        bool? simulateMissingOverride = null)
    {
        var requireMandatory = requireMandatoryOverride ?? IsTruthyEnv(RequireMediaToolsEnvVar);
        var simulateMissing = simulateMissingOverride ?? IsTruthyEnv(SimulateMissingToolsEnvVar);

        if (simulateMissing)
        {
            const string msg = "Simulated missing verified FFmpeg/FFprobe pair (DOWN2U_TEST_SIMULATE_MISSING_TOOLS=1).";
            return requireMandatory
                ? new MediaPrerequisiteEvaluation(false, null, null, true, SkipReason: null, FailureReason: msg)
                : new MediaPrerequisiteEvaluation(false, null, null, false, SkipReason: msg, FailureReason: null);
        }

        if (TryLocateVerifiedFfmpegPair(toolsDirOverride, out var ffmpegPath, out var ffprobePath, out var reason))
        {
            return new MediaPrerequisiteEvaluation(true, ffmpegPath, ffprobePath, requireMandatory, SkipReason: null, FailureReason: null);
        }

        return requireMandatory
            ? new MediaPrerequisiteEvaluation(false, null, null, true, SkipReason: null, FailureReason: reason)
            : new MediaPrerequisiteEvaluation(false, null, null, false, SkipReason: reason, FailureReason: null);
    }

    public static bool TryLocateVerifiedFfmpegPair(
        string? explicitToolsDir,
        out string? ffmpegPath,
        out string? ffprobePath,
        out string reason)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitToolsDir))
        {
            candidates.Add(explicitToolsDir.Trim());
        }
        else
        {
            var envDir = Environment.GetEnvironmentVariable(ToolsDirEnvVar);
            if (!string.IsNullOrWhiteSpace(envDir))
                candidates.Add(envDir.Trim());

            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "down2u",
                "bin"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "bin"));
        }

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            var ff = Path.Combine(dir, "ffmpeg.exe");
            var fp = Path.Combine(dir, "ffprobe.exe");
            if (!File.Exists(ff) || !File.Exists(fp))
                continue;

            // If sidecars exist, enforce SHA-256 verification before trusting the pair
            var ffSidecar = ff + ".sha256";
            var fpSidecar = fp + ".sha256";
            if (File.Exists(ffSidecar) && !VerifySha256Sidecar(ff, ffSidecar))
                continue;
            if (File.Exists(fpSidecar) && !VerifySha256Sidecar(fp, fpSidecar))
                continue;

            ffmpegPath = ff;
            ffprobePath = fp;
            reason = string.Empty;
            return true;
        }

        ffmpegPath = null;
        ffprobePath = null;
        reason = $"Verified ffmpeg.exe + ffprobe.exe pair not provisioned (checked {ToolsDirEnvVar} and %LOCALAPPDATA%\\down2u\\bin).";
        return false;
    }

    /// <summary>
    /// Copies the verified <c>ffmpeg.exe</c> and <c>ffprobe.exe</c> pair into an isolated test
    /// <see cref="AppPaths.ManagedToolsDirectory"/> with fresh SHA-256 sidecars, failing the test
    /// explicitly if the prerequisite pair is missing (never silently returning).
    /// </summary>
    public static (string FfmpegPath, string FfprobePath) ProvisionVerifiedPairInto(
        AppPaths isolatedPaths,
        string? explicitToolsDir = null)
    {
        var eval = Evaluate(explicitToolsDir);
        Assert.True(
            eval.IsReady && !string.IsNullOrWhiteSpace(eval.FfmpegPath) && !string.IsNullOrWhiteSpace(eval.FfprobePath),
            eval.FailureReason ?? eval.SkipReason ?? "Verified FFmpeg/FFprobe prerequisite pair is unavailable.");

        Directory.CreateDirectory(isolatedPaths.ManagedToolsDirectory);
        var dstFfmpeg = CopyWithSidecar(eval.FfmpegPath!, Path.Combine(isolatedPaths.ManagedToolsDirectory, "ffmpeg.exe"));
        var dstFfprobe = CopyWithSidecar(eval.FfprobePath!, Path.Combine(isolatedPaths.ManagedToolsDirectory, "ffprobe.exe"));
        return (dstFfmpeg, dstFfprobe);
    }

    private static bool VerifySha256Sidecar(string filePath, string sidecarPath)
    {
        try
        {
            var expectedHex = File.ReadAllText(sidecarPath).Trim().ToLowerInvariant();
            if (expectedHex.Length != 64)
                return false;
            var actualHex = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath))).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(expectedHex),
                System.Text.Encoding.ASCII.GetBytes(actualHex));
        }
        catch
        {
            return false;
        }
    }

    private static string CopyWithSidecar(string sourcePath, string destinationPath)
    {
        File.Copy(sourcePath, destinationPath, overwrite: true);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destinationPath))).ToLowerInvariant();
        File.WriteAllText(destinationPath + ".sha256", hash);
        return destinationPath;
    }

    private static bool IsTruthyEnv(string variableName)
    {
        var val = Environment.GetEnvironmentVariable(variableName);
        return !string.IsNullOrWhiteSpace(val) &&
               (val.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                val.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// xUnit <see cref="FactAttribute"/> for tests requiring a verified local <c>ffmpeg.exe</c> + <c>ffprobe.exe</c> pair.
/// In default/offline mode, marks the test explicitly as <c>Skipped</c> when tools are absent;
/// in mandatory media lane (<c>DOWN2U_TEST_REQUIRE_MEDIA_TOOLS=1</c>), runs and fails explicitly (BUG-035).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresFfmpegFactAttribute : FactAttribute
{
    public RequiresFfmpegFactAttribute()
    {
        var eval = VerifiedMediaToolsHelper.Evaluate();
        if (!eval.IsReady && !eval.RequireMandatory)
        {
            Skip = $"[MediaTools prerequisite missing] {eval.SkipReason} Set {VerifiedMediaToolsHelper.RequireMediaToolsEnvVar}=1 for mandatory failure.";
        }
    }
}
