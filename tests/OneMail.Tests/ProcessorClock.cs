using System.Diagnostics;

namespace RecursiveAI.OneMail.Tests;

/// <summary>
/// Test classes that bound cost by time run alone, after the parallel ones, so that the processor time of the process is theirs.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessorTimeTests
{
    public const string Name = "processor time";
}

/// <summary>
/// Processor time used since the start: unlike elapsed time it does not grow while a busy machine runs something else. The browser
/// has no such clock, so there it is elapsed time.
/// </summary>
public sealed class ProcessorClock
{
    private readonly Stopwatch? _wall;
    private readonly TimeSpan _start;

    private ProcessorClock()
    {
        if (OperatingSystem.IsBrowser())
        {
            _wall = Stopwatch.StartNew();
        }
        else
        {
            _start = Used();
        }
    }

    public static ProcessorClock StartNew() => new();

    public TimeSpan Elapsed => OperatingSystem.IsBrowser() ? _wall!.Elapsed : Used() - _start;

    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    private static TimeSpan Used()
    {
        using Process p = Process.GetCurrentProcess();
        return p.TotalProcessorTime;
    }
}
