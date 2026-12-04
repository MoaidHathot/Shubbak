using System.Runtime;
using Xunit;

namespace Shubbak.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationChecks : ICollectionFixture<AllocationGcMode>
{
    public const string Name = "Exact thread allocation measurements";
}

/// <summary>Use only with a non-parallel test collection: latency mode is process-wide.</summary>
public sealed class AllocationGcMode : IDisposable
{
    private readonly GCLatencyMode _previous = GCSettings.LatencyMode;

    public AllocationGcMode()
    {
        // dotnet/runtime#134724: .NET 10/11 can charge unused allocation-context
        // space to a thread when a background GC finishes, even if it only spins.
        // Join any collection already running before warming the measured work.
        GCSettings.LatencyMode = GCLatencyMode.Batch;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
    }

    public void Dispose() => GCSettings.LatencyMode = _previous;
}
