using HASNetMonitor.Core;

namespace HASNetMonitor.Tests;

/// <summary>
/// The GPU reading must match Task Manager: an engine's load is the sum of its
/// per-process readings, and the GPU's load is the busiest engine of ANY type.
/// The old code took the largest single 3D reading from a one-shot expansion,
/// which read 0% whenever the load was on another engine type or in a process
/// that started after startup. These pin the aggregation and the refresh diff
/// that fixes it, without touching PDH.
/// </summary>
public class GpuMonitorAggregationTests
{
    private static string PathFor(string instance) => $@"\GPU Engine({instance})\Utilization Percentage";

    private static (string, double) Reading(string instance, double value) => (PathFor(instance), value);

    [Fact]
    public void SumsOneEngineAcrossProcessesInsteadOfTakingTheLargestSingleReading()
    {
        // Two processes sharing eng_0: Task Manager reports 55, a per-instance
        // max would report 30.
        double? load = GpuMonitor.AggregateEngineLoad(new[]
        {
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 30.0),
            Reading("pid_2_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 25.0),
        });

        Assert.Equal(55.0, load);
    }

    [Fact]
    public void BusiestEngineOfAnyTypeWinsOverAnIdle3DEngine()
    {
        // A video workload saturating VideoDecode while 3D is idle: the 3D-only
        // filter reported 0 here.
        double? load = GpuMonitor.AggregateEngineLoad(new[]
        {
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 0.0),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_2_engtype_VideoDecode", 99.0),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_10_engtype_Copy", 4.0),
        });

        Assert.Equal(99.0, load);
    }

    [Fact]
    public void EnginesDoNotMergeAcrossAdaptersOrEngineNumbers()
    {
        double? load = GpuMonitor.AggregateEngineLoad(new[]
        {
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 60.0),
            Reading("pid_1_luid_0x00000000_0x0001535E_phys_0_eng_0_engtype_3D", 60.0),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_1_engtype_3D", 60.0),
        });

        Assert.Equal(60.0, load);
    }

    [Fact]
    public void ManyIdleInstancesDoNotDiluteTheLoad()
    {
        var readings = new List<(string, double)> { Reading("pid_9_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 80.0) };
        for (int i = 0; i < 400; i++)
        {
            readings.Add(Reading($"pid_{i}_luid_0x00000000_0x0001393E_phys_0_eng_5_engtype_Copy", 0.0));
        }

        Assert.Equal(80.0, GpuMonitor.AggregateEngineLoad(readings));
    }

    [Fact]
    public void ClampsASummedEngineAbove100()
    {
        double? load = GpuMonitor.AggregateEngineLoad(new[]
        {
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 70.0),
            Reading("pid_2_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", 60.0),
        });

        Assert.Equal(100.0, load);
    }

    [Fact]
    public void IgnoresNonFiniteAndNegativeReadings()
    {
        double? load = GpuMonitor.AggregateEngineLoad(new[]
        {
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D", double.NaN),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_2_engtype_VideoDecode", double.PositiveInfinity),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_10_engtype_Copy", -5.0),
            Reading("pid_1_luid_0x00000000_0x0001393E_phys_0_eng_3_engtype_Copy", 12.0),
        });

        Assert.Equal(12.0, load);
    }

    [Fact]
    public void NoUsableReadingReportsNothing()
    {
        Assert.Null(GpuMonitor.AggregateEngineLoad([]));
        Assert.Null(GpuMonitor.AggregateEngineLoad(new[] { Reading("pid_1_luid_0x0_0xA_phys_0_eng_0_engtype_3D", double.NaN) }));
    }

    [Theory]
    [InlineData(@"\\GPU Engine(pid_51948_luid_0x00000000_0x0001393E_phys_0_eng_0_engtype_3D)\Utilization Percentage", "luid_0x00000000_0x0001393e_phys_0_eng_0_engtype_3d")]
    [InlineData(@"\\GPU Engine(pid_1_luid_0x0_0xA_phys_0_eng_2_engtype_VideoDecode)\Utilization Percentage", "luid_0x0_0xa_phys_0_eng_2_engtype_videodecode")]
    [InlineData(@"\GPU Engine(some_instance)\Utilization Percentage", "some_instance")]
    [InlineData("no-instance-here", "no-instance-here")]
    public void EngineKeyDropsThePidAndKeepsThePhysicalEngine(string path, string expected)
    {
        Assert.Equal(expected, GpuMonitor.EngineKeyFor(path));
    }

    [Fact]
    public void EngineKeysMatchRegardlessOfPidAndCaseOfLuidPrefix()
    {
        Assert.Equal(
            GpuMonitor.EngineKeyFor(PathFor("pid_1_LUID_0x0_0xA_phys_0_eng_0_engtype_3D")),
            GpuMonitor.EngineKeyFor(PathFor("pid_999_luid_0x0_0xA_phys_0_eng_0_engtype_3D")));
    }

    [Fact]
    public void RefreshDiffAddsNewInstancesAndRemovesGoneOnes()
    {
        var known = new List<string> { PathFor("pid_1_luid_0x0_0xA_phys_0_eng_0_engtype_3D"), PathFor("pid_2_luid_0x0_0xA_phys_0_eng_0_engtype_3D") };
        var expanded = new List<string> { PathFor("pid_1_luid_0x0_0xA_phys_0_eng_0_engtype_3D"), PathFor("pid_3_luid_0x0_0xA_phys_0_eng_0_engtype_3D") };

        (List<string> add, List<string> remove) = GpuMonitor.ComputeRefreshDiff(expanded, known);

        Assert.Equal(new[] { PathFor("pid_3_luid_0x0_0xA_phys_0_eng_0_engtype_3D") }, add);
        Assert.Equal(new[] { PathFor("pid_2_luid_0x0_0xA_phys_0_eng_0_engtype_3D") }, remove);
    }

    [Fact]
    public void RefreshDiffIsEmptyWhenNothingChanged()
    {
        var paths = new List<string> { PathFor("pid_1_luid_0x0_0xA_phys_0_eng_0_engtype_3D") };

        (List<string> add, List<string> remove) = GpuMonitor.ComputeRefreshDiff(paths, paths);

        Assert.Empty(add);
        Assert.Empty(remove);
    }
}
