using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class D008GetDiskInfoFilterTests
{
    private static readonly DriveHealthInfo[] Available =
    [
        new("C:\\", 500, 120.5, 75.9),
        new("D:\\", 1000, 310.2, 69.0),
        new("E:\\", 2000, 900.0, 55.0),
    ];

    private static GetDiskInfoHandler Handler() =>
        new(NullLogger<GetDiskInfoHandler>.Instance, () => Available);

    private static async Task<CapabilityResult> ExecuteAsync(Dictionary<string, object> arguments) =>
        await Handler().ExecuteAsync(arguments, CancellationToken.None);

    private static async Task<GetDiskInfoResult> SuccessAsync(Dictionary<string, object> arguments)
    {
        var result = await ExecuteAsync(arguments);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        return Assert.IsType<GetDiskInfoResult>(result.OutputPayload);
    }

    [Fact]
    public async Task NoArguments_ReturnsEveryFixedDrive()
    {
        var result = await SuccessAsync(new());
        Assert.Equal(["C:\\", "D:\\", "E:\\"], result.Drives.Select(drive => drive.Name).ToArray());
        Assert.Empty(result.MissingDrives);
    }

    [Fact]
    public async Task SingleDrive_ReturnsOnlyThatDrive()
    {
        var result = await SuccessAsync(new() { ["drive"] = "D:" });
        var drive = Assert.Single(result.Drives);
        Assert.Equal("D:\\", drive.Name);
        Assert.Equal(310.2, drive.FreeGb);
        Assert.Equal(["D:"], result.RequestedDrives.ToArray());
        Assert.Empty(result.MissingDrives);
    }

    [Theory]
    [InlineData("d")]
    [InlineData("D:")]
    [InlineData("D:\\")]
    public async Task SingleDriveLabel_IsNormalizedByBinding(string label)
    {
        var result = await SuccessAsync(new() { ["drive"] = label });
        Assert.Equal("D:\\", Assert.Single(result.Drives).Name);
    }

    [Fact]
    public async Task MultipleDrives_PreserveRequestedOrder()
    {
        var result = await SuccessAsync(new() { ["drives"] = new[] { "D:", "C:" } });
        Assert.Equal(["D:\\", "C:\\"], result.Drives.Select(drive => drive.Name).ToArray());
    }

    [Fact]
    public async Task Exclusion_RemovesListedDriveFromAllDrives()
    {
        var result = await SuccessAsync(new() { ["excludeDrives"] = new[] { "C:" } });
        Assert.Equal(["D:\\", "E:\\"], result.Drives.Select(drive => drive.Name).ToArray());
    }

    [Fact]
    public async Task MissingDrive_IsReportedAndNeverFabricated()
    {
        var result = await SuccessAsync(new() { ["drive"] = "Z:" });
        Assert.Empty(result.Drives);
        Assert.Equal(["Z:"], result.MissingDrives.ToArray());
        Assert.Equal(["C:\\", "D:\\", "E:\\"], result.AvailableDrives.ToArray());
    }

    [Fact]
    public async Task PartialRequest_ReturnsAvailableDrivesAndMissingDisclosure()
    {
        var result = await SuccessAsync(new() { ["drives"] = new[] { "C:", "Z:" } });
        Assert.Equal("C:\\", Assert.Single(result.Drives).Name);
        Assert.Equal(["Z:"], result.MissingDrives.ToArray());
    }

    [Fact]
    public async Task InvalidDriveLabel_FailsValidation()
    {
        var result = await ExecuteAsync(new() { ["drive"] = "AB" });
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Contains("not valid", result.FailureMessage ?? string.Empty);
    }

    [Fact]
    public async Task MetricEcho_AndUsedSpace_AreComputedFromMeasuredValues()
    {
        var result = await SuccessAsync(new() { ["drive"] = "D:", ["metric"] = "used" });
        var drive = Assert.Single(result.Drives);
        Assert.Equal("used", result.RequestedMetric);
        Assert.Equal(689.8, drive.UsedGb);
    }

    [Fact]
    public void ArgumentContract_AcceptsDriveArgumentsAndRejectsUnknownOnes()
    {
        var valid = CapabilityArgumentCheck.Check(typeof(GetDiskInfoArgs), new Dictionary<string, object>
        {
            ["drive"] = "D:",
            ["drives"] = new[] { "C:" },
            ["excludeDrives"] = new[] { "E:" },
            ["metric"] = "free"
        });
        Assert.Empty(valid);

        var unknown = CapabilityArgumentCheck.Check(typeof(GetDiskInfoArgs),
            new Dictionary<string, object> { ["bogus"] = "x" });
        Assert.Contains(unknown, problem => problem.Message.Contains("Unknown", StringComparison.OrdinalIgnoreCase));
    }
}
