using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using Xunit;

namespace UniversalVideoDownloader.Tests;

/// <summary>
/// Regression tests for Stage 5 (P2/P3/P4) audit findings in exact FIX_PLAN.md order:
/// BUG-035, BUG-038, BUG-034, BUG-037.
/// </summary>
public sealed class Stage5RegressionTests : IDisposable
{
    private readonly string _tempDir;

    public Stage5RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"uvd_stage5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    // ==================== BUG-035: Missing prerequisites must Skip or Fail, never silently Pass ====================

    [Fact]
    public void Bug035_MediaToolPrerequisitePolicy_NeverCountsMissingToolsAsPassedAndEnforcesMandatoryLane()
    {
        // 1. Clean empty directory (no FFmpeg/FFprobe): optional lane -> SkipReason set; mandatory lane -> FailureReason set
        var emptyBin = Path.Combine(_tempDir, "empty_bin");
        Directory.CreateDirectory(emptyBin);

        var optMissing = VerifiedMediaToolsHelper.Evaluate(
            toolsDirOverride: emptyBin,
            requireMandatoryOverride: false,
            simulateMissingOverride: false);
        Assert.False(optMissing.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(optMissing.SkipReason));
        Assert.Null(optMissing.FailureReason);

        var mandMissing = VerifiedMediaToolsHelper.Evaluate(
            toolsDirOverride: emptyBin,
            requireMandatoryOverride: true,
            simulateMissingOverride: false);
        Assert.False(mandMissing.IsReady);
        Assert.Null(mandMissing.SkipReason);
        Assert.False(string.IsNullOrWhiteSpace(mandMissing.FailureReason));

        // 2. Simulated missing override works even when tools exist
        var simOpt = VerifiedMediaToolsHelper.Evaluate(requireMandatoryOverride: false, simulateMissingOverride: true);
        Assert.False(simOpt.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(simOpt.SkipReason));

        var simMand = VerifiedMediaToolsHelper.Evaluate(requireMandatoryOverride: true, simulateMissingOverride: true);
        Assert.False(simMand.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(simMand.FailureReason));

        // 3. Verified pair with valid SHA-256 sidecars passes readiness; tampered sidecar is rejected
        var validBin = Path.Combine(_tempDir, "valid_bin");
        Directory.CreateDirectory(validBin);
        foreach (var binName in new[] { "ffmpeg.exe", "ffprobe.exe" })
        {
            var p = Path.Combine(validBin, binName);
            var payload = Encoding.UTF8.GetBytes($"dummy-{binName}-payload");
            File.WriteAllBytes(p, payload);
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            File.WriteAllText(p + ".sha256", sha);
        }

        var readyEval = VerifiedMediaToolsHelper.Evaluate(
            toolsDirOverride: validBin,
            requireMandatoryOverride: true,
            simulateMissingOverride: false);
        Assert.True(readyEval.IsReady);
        Assert.Null(readyEval.SkipReason);
        Assert.Null(readyEval.FailureReason);

        // Tamper ffprobe.exe.sha256 -> pair must be rejected
        File.WriteAllText(Path.Combine(validBin, "ffprobe.exe.sha256"), new string('0', 64));
        var tamperedEval = VerifiedMediaToolsHelper.Evaluate(
            toolsDirOverride: validBin,
            requireMandatoryOverride: true,
            simulateMissingOverride: false);
        Assert.False(tamperedEval.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(tamperedEval.FailureReason));

        // 4. Verify every FFmpeg-dependent test method uses [RequiresFfmpegFact] (no silent early-return [Fact])
        var requiredTests = new (Type DeclaringType, string MethodName)[]
        {
            (typeof(InfrastructureTests), nameof(InfrastructureTests.HardwareAccelerationDetector_ProbesLocalFfmpeg)),
            (typeof(V205FeatureTests), nameof(V205FeatureTests.LocalConverter_RealFfmpegPipeline_TrimResizeLoudnormConcatAndCaptureFrame)),
            (typeof(V22AudioUpdateTests), nameof(V22AudioUpdateTests.AudioMetadataService_RoundTripsTagsAndNormalizedCoverArtAcrossRealFormats)),
            (typeof(V22AudioUpdateTests), nameof(V22AudioUpdateTests.AudioWaveformService_GenerateWaveformAsync_ExtractsCachesAndHonorsCancellation)),
            (typeof(V23MediaToolsTests), nameof(V23MediaToolsTests.LocalMediaConverter_CustomVideo_RealFfmpegConvertsMp4ToMkvAndGif)),
            (typeof(V23MediaToolsTests), nameof(V23MediaToolsTests.LocalMediaConverter_ExtractFramesBatchAsync_ExtractsPngSubfolderAndRespectsCap)),
            (typeof(V23MediaToolsTests), nameof(V23MediaToolsTests.AudioMetadataService_UpdateTags_UpdatesTextTagsAndRemovesCoverArt)),
            (typeof(V23MediaToolsTests), nameof(V23MediaToolsTests.VideoMetadataService_LosslessRoundtrip_PreservesOriginalAndPersistsTags)),
            (typeof(Stage1P0RegressionTests), nameof(Stage1P0RegressionTests.Bug002_ConcatenateAsync_RealFfmpeg_PreservesFirstSecondLastInputsAndHandlesContainerChange)),
            (typeof(Stage1P0RegressionTests), nameof(Stage1P0RegressionTests.Bug003_SyntheticRecording_PreservesSentinelOnCancelBeforeAndAfterFramesAndOverwritesOnlyOnSuccess)),
            (typeof(Stage2P1RegressionTests), nameof(Stage2P1RegressionTests.Bug013_ScreenRecorder_DifferentiatesFullSuccessPartialRecoveryAndUnreadableFailure)),
            (typeof(Stage2P1RegressionTests), nameof(Stage2P1RegressionTests.Bug011_TargetSizePresets_RealFfmpegEnforcesCapsAndRejectsInfeasibleClips)),
            (typeof(Stage3P2RegressionTests), nameof(Stage3P2RegressionTests.Bug015_OpusSampleRate_RealFfmpegCoercesLegacy44100To48000Hz)),
            (typeof(Stage3P2RegressionTests), nameof(Stage3P2RegressionTests.Bug016_AudioNormalization_PreservesBitrateSampleRateChannelsAndAvoids192kHzWavInflation)),
            (typeof(Stage3P2RegressionTests), nameof(Stage3P2RegressionTests.Bug020_LosslessTrim_ReportsMeasuredDurationAndKeyframeVarianceNotice))
        };

        foreach (var (type, methodName) in requiredTests)
        {
            var mi = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(mi);
            var attr = mi!.GetCustomAttribute<RequiresFfmpegFactAttribute>();
            Assert.NotNull(attr);
        }
    }

    // ==================== BUG-038: Job Object Win32 verification, degraded logging & fallback termination ====================

    [Fact]
    public async Task Bug038_WindowsJobObjectAndProcessRunner_VerifyNormalDegradedCancelRejectAndDisposeCleanup()
    {
        var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        Assert.True(File.Exists(psExe));

        // 1. Real Windows Job Object: active state + abrupt handle closure kills assigned disposable child automatically
        using (var realJob = new WindowsJobObject())
        {
            Assert.True(realJob.IsActive);
            Assert.Equal(JobObjectProtectionState.Active, realJob.ProtectionState);
            Assert.Equal(0, realJob.InitWin32ErrorCode);

            var childPsi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-Command", "[System.Threading.Thread]::Sleep(30000)" }
            };
            childPsi.Environment.Remove("PSModulePath");
            using var child = Process.Start(childPsi)!;

            try
            {
                var assign = realJob.AssignProcess(child);
                Assert.True(assign.Succeeded);
                Assert.False(assign.IsDegraded);
                Assert.Equal("Assigned", assign.Stage);

                // Closing the Job Object handle simulates abrupt host exit under JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                realJob.Dispose();
                Assert.Equal(JobObjectProtectionState.Disposed, realJob.ProtectionState);
                Assert.True(child.WaitForExit(4000), "Child assigned to WindowsJobObject should terminate when Job handle closes.");
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
            }
        }

        // 2. Injected CreateJobObject failure -> Degraded state + captured Win32 error
        var createFailNative = new FakeJobObjectNative(createReturn: IntPtr.Zero, setInfoReturn: true, assignReturn: true, lastError: 5);
        using (var degradedCreateJob = new WindowsJobObject(createFailNative))
        {
            Assert.False(degradedCreateJob.IsActive);
            Assert.Equal(JobObjectProtectionState.Degraded, degradedCreateJob.ProtectionState);
            Assert.Equal("CreateJobObject", degradedCreateJob.InitFailureStage);
            Assert.Equal(5, degradedCreateJob.InitWin32ErrorCode);
        }

        // 3. Injected SetInformationJobObject failure -> Degraded state + closes unusable handle (no leak!)
        var setInfoFailNative = new FakeJobObjectNative(createReturn: new IntPtr(0x1234), setInfoReturn: false, assignReturn: true, lastError: 50);
        using (var degradedSetInfoJob = new WindowsJobObject(setInfoFailNative))
        {
            Assert.False(degradedSetInfoJob.IsActive);
            Assert.Equal(JobObjectProtectionState.Degraded, degradedSetInfoJob.ProtectionState);
            Assert.Equal("SetInformationJobObject", degradedSetInfoJob.InitFailureStage);
            Assert.Equal(50, degradedSetInfoJob.InitWin32ErrorCode);
            Assert.Equal(1, setInfoFailNative.CloseHandleCalls);
        }

        // 4. Injected AssignProcessToJobObject refusal under FallbackWithWarning:
        //    logs sanitized Win32 warning, supports clean cancellation AND Dispose kills active degraded child
        var logPaths = new AppPaths(Path.Combine(_tempDir, "appdata_bug038"));
        var logger = new DiagnosticsLogger(logPaths);
        var assignFailNative = new FakeJobObjectNative(createReturn: new IntPtr(0x5678), setInfoReturn: true, assignReturn: false, lastError: 5);
        using (var degradedRunner = new ProcessRunner(new WindowsJobObject(assignFailNative), logger, JobObjectFailurePolicy.FallbackWithWarning))
        {
            using var cancelCts = new CancellationTokenSource();
            var cancelTask = degradedRunner.RunStreamingAsync(
                psExe,
                ["-NoProfile", "-Command", "[Console]::WriteLine('READY'); [System.Threading.Thread]::Sleep(30000)"],
                onStdoutLine: line =>
                {
                    if (line.Contains("READY", StringComparison.Ordinal))
                        cancelCts.Cancel();
                },
                cancellationToken: cancelCts.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
            Assert.True(degradedRunner.DegradedAssignmentCount >= 1);
            Assert.NotNull(degradedRunner.LastJobObjectWarning);
            Assert.Contains("AssignProcessToJobObject", degradedRunner.LastJobObjectWarning!, StringComparison.Ordinal);
            Assert.Contains("Win32Error=5", degradedRunner.LastJobObjectWarning!, StringComparison.Ordinal);
            Assert.Equal(0, degradedRunner.TrackedFallbackProcessCount);

            var logText = await logger.ReadRecentLogsAsync(200);
            Assert.Contains("Win32Error=5", logText);
            Assert.DoesNotContain(Environment.SystemDirectory, logText, StringComparison.OrdinalIgnoreCase);

            // Now test Dispose killing an active degraded fallback-tracked process
            var startedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var activeTask = degradedRunner.RunStreamingAsync(
                psExe,
                ["-NoProfile", "-Command", "[Console]::WriteLine($PID); [System.Threading.Thread]::Sleep(30000)"],
                onStdoutLine: line =>
                {
                    if (int.TryParse(line.Trim(), out var pid))
                        startedTcs.TrySetResult(pid);
                });

            var childPid = await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(degradedRunner.TrackedFallbackProcessCount >= 1);

            degradedRunner.Dispose();
            try { await activeTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

            var survived = IsProcessAlive(childPid);
            Assert.False(survived, $"Fallback-tracked degraded child PID {childPid} survived ProcessRunner.Dispose()!");
        }

        // 5. Injected AssignProcessToJobObject refusal under RejectUnsupervised:
        //    throws InvalidOperationException and immediately terminates the child
        var rejectNative = new FakeJobObjectNative(createReturn: new IntPtr(0x9999), setInfoReturn: true, assignReturn: false, lastError: 5);
        using (var strictRunner = new ProcessRunner(new WindowsJobObject(rejectNative), logger, JobObjectFailurePolicy.RejectUnsupervised))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                strictRunner.RunBufferedAsync(psExe, ["-NoProfile", "-Command", "[System.Threading.Thread]::Sleep(30000)"]));
            Assert.Contains("Refusing unsupervised child process", ex.Message, StringComparison.Ordinal);
            Assert.Contains("Win32Error=5", ex.Message, StringComparison.Ordinal);
        }
    }

    // ==================== BUG-034: CI/Release script blocks version drift, partial sets & missing licenses ====================

    [Fact]
    public async Task Bug034_ReleaseVerifier_BlocksDivergentTagPartialSetAndMissingLicensesWhileAllowingExplicitManualSkip()
    {
        var repoRoot = FindRepositoryRoot();
        var verifyScript = Path.Combine(repoRoot, "installer", "verify-release.ps1");
        Assert.True(File.Exists(verifyScript));

        var expectedVersion = ReadRepoVersion(repoRoot);

        // 1. Positive: real repo version & license parity passes
        var repoCheck = await RunPowerShellScriptAsync(verifyScript, ["-RepoRoot", repoRoot, "-CheckVersionsOnly", "-ExpectedTag", $"refs/tags/v{expectedVersion}"]);
        Assert.True(repoCheck.ExitCode == 0, $"Repo version parity failed:\n{repoCheck.StdOut}\n{repoCheck.StdErr}");
        Assert.Contains($"RELEASE_VERSION={expectedVersion}", repoCheck.StdOut);

        // 2. Negative: divergent Git tag blocks release
        var badTag = await RunPowerShellScriptAsync(verifyScript, ["-RepoRoot", repoRoot, "-CheckVersionsOnly", "-ExpectedTag", "refs/tags/v9.9.9"]);
        Assert.NotEqual(0, badTag.ExitCode);

        // 3. Negative: synthetic repo with mismatched down2u.iss vs Directory.Build.props blocks release
        var badRepo = CreateSyntheticRepoMetadata(Path.Combine(_tempDir, "bad_iss_repo"), expectedVersion, issVersion: "0.0.1");
        var badIss = await RunPowerShellScriptAsync(verifyScript, ["-RepoRoot", badRepo, "-CheckVersionsOnly"]);
        Assert.NotEqual(0, badIss.ExitCode);

        // 4. Positive: complete valid synthetic dist passes -RequireCompleteSet
        var goodRepo = CreateSyntheticRepoMetadata(Path.Combine(_tempDir, "good_repo"), expectedVersion, expectedVersion);
        var goodDist = Path.Combine(goodRepo, "dist");
        CreateSyntheticCompleteDist(goodDist, expectedVersion, includeInstaller: true, includeArm64: true, omitZipEntry: null);

        var completePass = await RunPowerShellScriptAsync(verifyScript, [
            "-RepoRoot", goodRepo,
            "-DistDir", goodDist,
            "-RequireCompleteSet",
            "-ExpectedTag", $"v{expectedVersion}"
        ]);
        Assert.True(completePass.ExitCode == 0, $"Complete synthetic release failed:\n{completePass.StdOut}\n{completePass.StdErr}");

        // 5. Negative: missing Setup installer blocks -RequireCompleteSet (simulating missing ISCC in CI)
        var noSetupDist = Path.Combine(_tempDir, "dist_no_setup");
        CreateSyntheticCompleteDist(noSetupDist, expectedVersion, includeInstaller: false, includeArm64: true, omitZipEntry: null);

        var blockedNoSetup = await RunPowerShellScriptAsync(verifyScript, [
            "-RepoRoot", goodRepo,
            "-DistDir", noSetupDist,
            "-RequireCompleteSet"
        ]);
        Assert.NotEqual(0, blockedNoSetup.ExitCode);

        // 6. Positive: explicit manual -AllowSkipInstaller succeeds for portable-only manual build
        var manualSkipOk = await RunPowerShellScriptAsync(verifyScript, [
            "-RepoRoot", goodRepo,
            "-DistDir", noSetupDist,
            "-AllowSkipInstaller"
        ]);
        Assert.True(manualSkipOk.ExitCode == 0, $"Manual -AllowSkipInstaller should pass:\n{manualSkipOk.StdOut}\n{manualSkipOk.StdErr}");

        // 7. Negative: corrupted SHA-256 in CHECKSUMS.txt blocks release
        var badHashDist = Path.Combine(_tempDir, "dist_bad_hash");
        CreateSyntheticCompleteDist(badHashDist, expectedVersion, includeInstaller: true, includeArm64: true, omitZipEntry: null);
        var checksumsPath = Path.Combine(badHashDist, "CHECKSUMS.txt");
        var checksumsText = await File.ReadAllTextAsync(checksumsPath);
        await File.WriteAllTextAsync(checksumsPath, Regex.Replace(checksumsText, "^[0-9a-f]{64}", new string('f', 64), RegexOptions.Multiline));

        var blockedBadHash = await RunPowerShellScriptAsync(verifyScript, [
            "-RepoRoot", goodRepo,
            "-DistDir", badHashDist,
            "-RequireCompleteSet"
        ]);
        Assert.NotEqual(0, blockedBadHash.ExitCode);

        // 8. Negative: portable ZIP missing mandatory THIRD_PARTY_LICENSES.md or bin/ffprobe.exe.sha256 blocks release
        foreach (var missingEntry in new[] { "THIRD_PARTY_LICENSES.md", "bin/ffprobe.exe.sha256" })
        {
            var brokenZipDist = Path.Combine(_tempDir, $"dist_missing_{missingEntry.Replace('/', '_')}");
            CreateSyntheticCompleteDist(brokenZipDist, expectedVersion, includeInstaller: true, includeArm64: true, omitZipEntry: missingEntry);
            var blockedZip = await RunPowerShellScriptAsync(verifyScript, [
                "-RepoRoot", goodRepo,
                "-DistDir", brokenZipDist,
                "-RequireCompleteSet"
            ]);
            Assert.NotEqual(0, blockedZip.ExitCode);
        }
    }

    // ==================== BUG-037: Docs version alignment, dated security policy & platform alias contract ====================

    [Fact]
    public void Bug037_DocsSecurityAndPlatformRegistry_StaySynchronizedWithCurrentVersionAndAllAliases()
    {
        var repoRoot = FindRepositoryRoot();
        var currentVersion = ReadRepoVersion(repoRoot);
        var versionParts = currentVersion.Split('.');
        var currentLine = $"{versionParts[0]}.{versionParts[1]}.x";

        // 1. SECURITY.md lists current release line as supported and includes an explicit review date
        var securityMd = File.ReadAllText(Path.Combine(repoRoot, "SECURITY.md"), Encoding.UTF8);
        Assert.Contains($"| {currentLine}", securityMd, StringComparison.Ordinal);
        Assert.Contains($"current release: `{currentVersion}`", securityMd, StringComparison.Ordinal);
        Assert.Matches(@"Last reviewed:\s*\d{4}-\d{2}-\d{2}", securityMd);

        // 2. PLATFORM_COMPATIBILITY.md distinguishes current app version from last live verification date
        var compatMd = File.ReadAllText(Path.Combine(repoRoot, "docs", "PLATFORM_COMPATIBILITY.md"), Encoding.UTF8);
        Assert.Contains($"down2u v{currentVersion}", compatMd, StringComparison.Ordinal);
        Assert.Contains("Última verificação ao vivo", compatMd, StringComparison.Ordinal);

        // 3. Explicit regression check for snd.sc (SoundCloud) and wixmp.com (DeviantArt)
        Assert.Equal("soundcloud", PlatformRegistry.Detect(new Uri("https://snd.sc/demo-track")).Id);
        Assert.Equal("deviantart", PlatformRegistry.Detect(new Uri("https://images-wixmp-ed30a86b8c4ca887773594c2.wixmp.com/f/demo.png")).Id);

        // 4. Contract test: EVERY concrete domain documented in rows 1..32 of PLATFORM_COMPATIBILITY.md
        //    must map to a non-generic platform in PlatformRegistry.Detect(...)
        var checkedAliases = 0;
        foreach (var line in compatMd.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Regex.IsMatch(line, @"^\|\s*\d+\s*\|"))
                continue;

            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length < 4)
                continue;

            var platformName = cells[2].Replace("**", "", StringComparison.Ordinal).Trim();
            var domainsCell = cells[3];

            foreach (Match m in Regex.Matches(domainsCell, @"`([^`]+)`"))
            {
                var token = m.Groups[1].Value.Trim();
                // Skip path-only examples like /videos/watch/ or /w/
                if (token.StartsWith("/", StringComparison.Ordinal))
                    continue;

                var sampleUrl = token.Contains("/", StringComparison.Ordinal)
                    ? "https://" + token.Replace("...", "12345", StringComparison.Ordinal)
                    : "https://" + token.Replace("*", "demo", StringComparison.Ordinal) + "/sample";

                var detected = PlatformRegistry.Detect(new Uri(sampleUrl));
                Assert.NotEqual("generic", detected.Id);
                checkedAliases++;
            }
        }

        Assert.True(checkedAliases >= 55, $"Expected to verify all documented platform domain aliases (>= 55), verified {checkedAliases}.");
    }

    private static string ReadRepoVersion(string repoRoot)
    {
        var doc = XDocument.Load(Path.Combine(repoRoot, "Directory.Build.props"));
        var version = doc.Descendants("Version").FirstOrDefault()?.Value?.Trim();
        Assert.False(string.IsNullOrWhiteSpace(version));
        return version!;
    }

    private static string CreateSyntheticRepoMetadata(string dir, string propsVersion, string issVersion)
    {
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "installer"));
        Directory.CreateDirectory(Path.Combine(dir, "docs"));

        File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), $"""
            <Project>
              <PropertyGroup>
                <Version>{propsVersion}</Version>
                <AssemblyVersion>{propsVersion}.0</AssemblyVersion>
                <FileVersion>{propsVersion}.0</FileVersion>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "installer", "down2u.iss"), $"#define MyAppVersion \"{issVersion}\"\n");
        File.WriteAllText(Path.Combine(dir, "LICENSE"), "MIT License\n");
        File.WriteAllText(Path.Combine(dir, "docs", "THIRD_PARTY_LICENSES.md"), "# Third-Party Licenses\n");
        return dir;
    }

    private static void CreateSyntheticCompleteDist(
        string distDir,
        string version,
        bool includeInstaller,
        bool includeArm64,
        string? omitZipEntry)
    {
        Directory.CreateDirectory(distDir);
        var entries = new[]
        {
            "down2u.exe",
            "portable.marker",
            "LICENSE",
            "THIRD_PARTY_LICENSES.md",
            "bin/yt-dlp.exe",
            "bin/yt-dlp.exe.sha256",
            "bin/ffmpeg.exe",
            "bin/ffmpeg.exe.sha256",
            "bin/ffprobe.exe",
            "bin/ffprobe.exe.sha256",
            "extension/down2u-companion/manifest.json",
            "extension/down2u-companion-firefox/manifest.json"
        };

        var rids = includeArm64 ? new[] { "win-x64", "win-arm64" } : new[] { "win-x64" };
        foreach (var rid in rids)
        {
            var zipPath = Path.Combine(distDir, $"down2u-{version}-{rid}-portable.zip");
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var rel in entries)
            {
                if (!string.IsNullOrWhiteSpace(omitZipEntry) &&
                    string.Equals(rel, omitZipEntry, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var entry = zip.CreateEntry(rel);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write($"synthetic-{rid}-{rel}");
            }
        }

        if (includeInstaller)
        {
            var setupPath = Path.Combine(distDir, $"down2u-Setup-{version}-win-x64.exe");
            File.WriteAllBytes(setupPath, Encoding.UTF8.GetBytes($"synthetic-setup-{version}"));
        }

        var files = Directory.GetFiles(distDir)
            .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        var lines = files.Select(f =>
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant();
            return $"{hash}  {Path.GetFileName(f)}";
        });
        File.WriteAllLines(Path.Combine(distDir, "CHECKSUMS.txt"), lines, new UTF8Encoding(false));
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "UniversalVideoDownloader.slnx")) &&
                File.Exists(Path.Combine(dir.FullName, "installer", "verify-release.ps1")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellScriptAsync(
        string scriptPath,
        IEnumerable<string> arguments)
    {
        var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // Isolate Windows PowerShell 5.1 from any inherited PowerShell 7 PSModulePath on CI runners
        psi.Environment.Remove("PSModulePath");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed starting PowerShell.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private sealed class FakeJobObjectNative(IntPtr createReturn, bool setInfoReturn, bool assignReturn, int lastError)
        : IWindowsJobObjectNative
    {
        public int CloseHandleCalls { get; private set; }

        public IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName) => createReturn;
        public bool SetExtendedLimitInformation(IntPtr hJob, uint limitFlags) => setInfoReturn;
        public bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess) => assignReturn;
        public bool CloseHandle(IntPtr hObject)
        {
            CloseHandleCalls++;
            return true;
        }
        public int GetLastWin32Error() => lastError;
    }
}
