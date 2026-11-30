#region

using System.Runtime.InteropServices;
#if NET11_0_OR_GREATER
using System.Diagnostics;
#endif

#endregion

namespace StageKit.Primitives.System;

/// <summary>
/// Represents the completed output of a process.
/// </summary>
/// <remarks>
/// Mirrors the .NET 11 <c>System.Diagnostics.ProcessTextOutput</c> data on every target framework while keeping a flat
/// <see cref="ExitCode"/> and the <c>-1</c> failure convention used by <see cref="ProcessHelper"/>.
/// </remarks>
public sealed record ProcessOutput
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessOutput"/> class.
    /// </summary>
    /// <param name="exitCode">The process exit code.</param>
    /// <param name="standardOutput">The text written to standard output.</param>
    /// <param name="standardError">The text written to standard error.</param>
    public ProcessOutput(int exitCode, string standardOutput, string standardError)
        : this(exitCode, standardOutput, standardError, 0, false, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessOutput"/> class with process identity and termination details.
    /// </summary>
    /// <param name="exitCode">The process exit code.</param>
    /// <param name="standardOutput">The text written to standard output.</param>
    /// <param name="standardError">The text written to standard error.</param>
    /// <param name="processId">The identifier of the process, or zero when it did not start.</param>
    /// <param name="canceled">
    /// <see langword="true"/> when the process was killed because a timeout elapsed or cancellation was requested.
    /// </param>
    /// <param name="signal">The signal that terminated the process on Unix, if any.</param>
    public ProcessOutput(
        int exitCode,
        string standardOutput,
        string standardError,
        int processId,
        bool canceled,
        PosixSignal? signal)
    {
        ExitCode = exitCode;
        StandardOutput = standardOutput;
        StandardError = standardError;
        ProcessId = processId;
        Canceled = canceled;
        Signal = signal;
    }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessOutput"/> class from a .NET 11 captured process result.
    /// </summary>
    /// <param name="output">The result returned by <see cref="Process.RunAndCaptureText(ProcessStartInfo, TimeSpan?)"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="output"/> is <see langword="null"/>.</exception>
    public ProcessOutput(ProcessTextOutput output)
        : this(
            (output ?? throw new ArgumentNullException(nameof(output))).ExitStatus.ExitCode,
            output.StandardOutput,
            output.StandardError,
            output.ProcessId,
            output.ExitStatus.Canceled,
            output.ExitStatus.Signal)
    {
    }
#endif

    /// <summary>
    /// Gets the process exit code, or <c>-1</c> when the process could not be started.
    /// </summary>
    public int ExitCode { get; }

    /// <summary>
    /// Gets the text written to standard output.
    /// </summary>
    public string StandardOutput { get; }

    /// <summary>
    /// Gets the text written to standard error.
    /// </summary>
    public string StandardError { get; }

    /// <summary>
    /// Gets the identifier of the process, or zero when the process did not start or the identifier is unknown.
    /// </summary>
    public int ProcessId { get; }

    /// <summary>
    /// Gets a value indicating whether the process was killed because a timeout elapsed or cancellation was requested.
    /// </summary>
    /// <remarks>
    /// The <see cref="ProcessHelper"/> capture methods throw <see cref="OperationCanceledException"/> on cancellation
    /// instead of returning a result, so their results report <see langword="false"/>.
    /// </remarks>
    public bool Canceled { get; }

    /// <summary>
    /// Gets the signal that terminated the process on Unix, or <see langword="null"/> when it exited normally.
    /// </summary>
    /// <remarks>
    /// Reported only on .NET 11 or later, where the runtime exposes it. Earlier target frameworks return
    /// <see langword="null"/> because a signal cannot be told apart from an ordinary exit code of 128 or more.
    /// </remarks>
    public PosixSignal? Signal { get; }

    /// <summary>
    /// Gets a value indicating whether the process completed successfully.
    /// </summary>
    public bool Succeeded => ExitCode == 0;
}
