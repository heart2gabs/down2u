using System.Diagnostics;
using System.Net;
using System.Text;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.Infrastructure.ProcessManagement;

public sealed record ProcessExecutionResult(int ExitCode, string StandardOutput, string StandardError);

public sealed class ProcessRunner : IDisposable
{
    private readonly WindowsJobObject _jobObject = new();

    public async Task<ProcessExecutionResult> RunBufferedAsync(
        string executablePath,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        linkedCts?.CancelAfter(timeout!.Value);
        var effectiveToken = linkedCts?.Token ?? cancellationToken;

        try
        {
            var exitCode = await RunStreamingAsync(
                executablePath,
                arguments,
                onStdoutLine: line => stdout.AppendLine(line),
                onStderrLine: line => stderr.AppendLine(line),
                workingDirectory: workingDirectory,
                cancellationToken: effectiveToken).ConfigureAwait(false);

            return new ProcessExecutionResult(exitCode, stdout.ToString(), stderr.ToString());
        }
        catch (OperationCanceledException) when (linkedCts is not null && linkedCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Process '{Path.GetFileName(executablePath)}' timed out after {timeout!.Value.TotalSeconds:F0}s.");
        }
    }

    public async Task<int> RunStreamingAsync(
        string executablePath,
        IEnumerable<string> arguments,
        Action<string>? onStdoutLine = null,
        Action<string>? onStderrLine = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) ||
            !Path.IsPathFullyQualified(executablePath) ||
            !File.Exists(executablePath))
        {
            throw new InvalidOperationException("An explicit existing executable path is required.");
        }

        var argList = arguments.ToList();
        var exeFileName = Path.GetFileName(executablePath);

        if (exeFileName.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
        {
            await ValidateTrailingMediaUrlsAsync(argList, cancellationToken).ConfigureAwait(false);

            // Prevent external user config files or third-party yt-dlp plugins from executing arbitrary code
            if (!argList.Contains("--no-plugin-dirs", StringComparer.Ordinal))
                argList.Insert(0, "--no-plugin-dirs");
            if (!argList.Contains("--ignore-config", StringComparer.Ordinal))
                argList.Insert(0, "--ignore-config");
        }
        else if (exeFileName.Equals("gallery-dl.exe", StringComparison.OrdinalIgnoreCase))
        {
            await ValidateTrailingMediaUrlsAsync(argList, cancellationToken).ConfigureAwait(false);

            // Prevent external user gallery-dl config files from executing hooks/postprocessors
            if (!argList.Contains("--ignore-config", StringComparer.Ordinal))
                argList.Insert(0, "--ignore-config");
        }

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        // Strict ArgumentList usage eliminates shell command injection completely
        foreach (var arg in argList)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process: {Path.GetFileName(executablePath)}");
        }

        _jobObject.TryAssignProcess(process);

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process may have exited concurrently
            }
        });

        var stdoutTask = ReadStreamLinesAsync(process.StandardOutput, onStdoutLine, cancellationToken);
        var stderrTask = ReadStreamLinesAsync(process.StandardError, onStderrLine, cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race
            }
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return process.ExitCode;
    }

    public async Task<int> RunBinaryStdoutAsync(
        string executablePath,
        IEnumerable<string> arguments,
        Func<Stream, CancellationToken, Task> consumeStdoutAsync,
        Action<string>? onStderrLine = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) ||
            !Path.IsPathFullyQualified(executablePath) ||
            !File.Exists(executablePath))
        {
            throw new InvalidOperationException("An explicit existing executable path is required.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process: {Path.GetFileName(executablePath)}");
        }

        _jobObject.TryAssignProcess(process);

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore race
            }
        });

        var stdoutTask = consumeStdoutAsync(process.StandardOutput.BaseStream, cancellationToken);
        var stderrTask = ReadStreamLinesAsync(process.StandardError, onStderrLine, cancellationToken);

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore race
            }
            throw;
        }

        return process.ExitCode;
    }

    public static List<string> NormalizeToolArguments(string executablePath, IEnumerable<string> arguments)
    {
        var argList = arguments.ToList();
        var exeFileName = Path.GetFileName(executablePath);

        if (exeFileName.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!argList.Contains("--no-plugin-dirs", StringComparer.Ordinal))
                argList.Insert(0, "--no-plugin-dirs");
            if (!argList.Contains("--ignore-config", StringComparer.Ordinal))
                argList.Insert(0, "--ignore-config");
        }
        else if (exeFileName.Equals("gallery-dl.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!argList.Contains("--ignore-config", StringComparer.Ordinal))
                argList.Insert(0, "--ignore-config");
        }

        return argList;
    }

    private static async Task ValidateTrailingMediaUrlsAsync(List<string> argList, CancellationToken cancellationToken)
    {
        // Also validate any optional --referer argument strictly against SSRF & header injection (v2.3 HLS)
        for (var i = 0; i < argList.Count - 1; i++)
        {
            if (argList[i].Equals("--referer", StringComparison.OrdinalIgnoreCase))
            {
                var refValidation = UrlValidator.ValidateReferer(argList[i + 1]);
                if (!refValidation.IsValid || refValidation.NormalizedUri is null)
                    throw new InvalidOperationException("Invalid referer URL.");

                var refAddresses = await Dns.GetHostAddressesAsync(refValidation.NormalizedUri.IdnHost, cancellationToken).ConfigureAwait(false);
                if (refAddresses.Length == 0 || !refAddresses.All(PublicNetworkAddress.IsAllowed))
                    throw new InvalidOperationException("Non-public referer host blocked.");
            }
        }

        var separatorIndex = argList.LastIndexOf("--");
        if (separatorIndex < 0 || separatorIndex + 1 >= argList.Count)
            return;

        for (var i = separatorIndex + 1; i < argList.Count; i++)
        {
            var validation = UrlValidator.Validate(argList[i]);
            if (!validation.IsValid || validation.NormalizedUri is null)
                throw new InvalidOperationException("Invalid media URL.");

            var addresses = await Dns.GetHostAddressesAsync(validation.NormalizedUri.IdnHost, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0 || !addresses.All(PublicNetworkAddress.IsAllowed))
                throw new InvalidOperationException("Non-public media host blocked.");
        }
    }

    private static async Task ReadStreamLinesAsync(
        StreamReader reader,
        Action<string>? callback,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;

                callback?.Invoke(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation
        }
    }

    public void Dispose()
    {
        _jobObject.Dispose();
    }
}
