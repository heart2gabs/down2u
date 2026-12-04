using System.Diagnostics;
using System.Text;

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

        var exitCode = await RunStreamingAsync(
            executablePath,
            arguments,
            onStdoutLine: line => stdout.AppendLine(line),
            onStderrLine: line => stderr.AppendLine(line),
            workingDirectory: workingDirectory,
            cancellationToken: effectiveToken).ConfigureAwait(false);

        return new ProcessExecutionResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    public async Task<int> RunStreamingAsync(
        string executablePath,
        IEnumerable<string> arguments,
        Action<string>? onStdoutLine = null,
        Action<string>? onStderrLine = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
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
