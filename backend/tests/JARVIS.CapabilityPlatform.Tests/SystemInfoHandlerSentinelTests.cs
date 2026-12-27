using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Infrastructure.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// F37: system-info handlers must not report success with placeholder readings
/// (-1% CPU, 0 GB RAM, or a "present, 0%" battery from a failed API call).
/// </summary>
public sealed class SystemInfoHandlerSentinelTests
{
    private static readonly Dictionary<string, object> NoArgs = new();

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(101)]
    public async Task Cpu_InvalidReading_IsFailure(double reading)
    {
        var handler = new GetCpuInfoHandler(NullLogger<GetCpuInfoHandler>.Instance) { ReadCpuUsage = () => reading };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task Cpu_ValidReading_IsSuccess()
    {
        var handler = new GetCpuInfoHandler(NullLogger<GetCpuInfoHandler>.Instance) { ReadCpuUsage = () => 12.5 };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Theory]
    [InlineData(100, 150, 50, 50)]   // half the time idle
    [InlineData(200, 200, 0, 0)]     // fully idle
    [InlineData(0, 40, 160, 100)]    // fully busy
    [InlineData(0, 0, 0, -1)]        // the clocks did not move
    public void Cpu_PercentIsTheShareOfTimeNotIdle(long idle, long kernel, long user, double expected) =>
        Assert.Equal(expected, CpuUsage.Percent(new(10, 20, 30), new(10 + idle, 20 + kernel, 30 + user)));

    [Fact]
    public void Cpu_RealReadings_AreValidPercentages()
    {
        for (var i = 0; i < 3; i++) Assert.InRange(CpuUsage.Read(), 0, 100);
    }

    [Theory]
    [InlineData(-1, -1)]    // WMI failed
    [InlineData(0, 0)]      // old fallback value
    [InlineData(16000, -1)] // free-memory query failed
    [InlineData(16000, 17000)]
    public async Task Memory_InvalidReading_IsFailure(long total, long used)
    {
        var handler = new GetMemoryInfoHandler(NullLogger<GetMemoryInfoHandler>.Instance) { ReadMemory = () => (total, used) };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task Memory_ValidReading_IsSuccess()
    {
        var handler = new GetMemoryInfoHandler(NullLogger<GetMemoryInfoHandler>.Instance) { ReadMemory = () => (16000, 8000) };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public void Memory_NativeReading_IsSane()
    {
        var memory = SystemMemory.Read();
        Assert.NotNull(memory);
        Assert.True(memory!.Value.TotalMb > 0);
        Assert.InRange(memory.Value.UsedMb, 0, memory.Value.TotalMb);
    }

    [Fact]
    public async Task Battery_ApiFailure_IsFailure()
    {
        var handler = new GetBatteryInfoHandler(NullLogger<GetBatteryInfoHandler>.Instance) { ReadPowerStatus = () => null };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task Battery_UnknownStatus_IsFailure()
    {
        var handler = new GetBatteryInfoHandler(NullLogger<GetBatteryInfoHandler>.Instance)
        {
            ReadPowerStatus = () => new PowerStatusReading(ACLineStatus: 255, BatteryFlag: 255, BatteryLifePercent: 255)
        };
        var result = await handler.ExecuteAsync(NoArgs, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public void Battery_NoSystemBattery_IsNotPresentAndNotCharging()
    {
        var info = GetBatteryInfoHandler.ToBatteryInfo(new PowerStatusReading(1, 128, 255));
        Assert.False(info.IsPresent);
        Assert.False(info.IsCharging);
        Assert.Equal(-1, info.ChargePercent);
    }

    [Fact]
    public void Battery_ChargingOnAc_IsReported()
    {
        // BatteryFlag 8|1 = charging + high
        var info = GetBatteryInfoHandler.ToBatteryInfo(new PowerStatusReading(1, 9, 80));
        Assert.True(info.IsPresent);
        Assert.True(info.IsCharging);
        Assert.True(info.IsOnAcPower);
        Assert.Equal(80, info.ChargePercent);
    }
}
