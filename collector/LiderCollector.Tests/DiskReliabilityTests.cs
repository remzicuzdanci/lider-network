using LiderCollector.Modules;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Disk reliability values: what the drive provides is kept, what it does not is null (never 0 or a guess).</summary>
public class DiskReliabilityTests
{
    [Fact]
    public void Values_outside_their_valid_range_or_not_provided_are_null()
    {
        Assert.Equal(38, DiskReliability.Temperature(38)); Assert.Null(DiskReliability.Temperature(0)); Assert.Null(DiskReliability.Temperature(255)); Assert.Null(DiskReliability.Temperature(null));
        Assert.Equal(0, DiskReliability.Wear(0)); Assert.Equal(100, DiskReliability.Wear(100)); Assert.Null(DiskReliability.Wear(255)); Assert.Null(DiskReliability.Wear(-1)); Assert.Null(DiskReliability.Wear(null));
        Assert.Equal(12345, DiskReliability.PowerOnHours(12345)); Assert.Null(DiskReliability.PowerOnHours(-5)); Assert.Null(DiskReliability.PowerOnHours(null));
        Assert.Equal(0, DiskReliability.Errors(0)); Assert.Null(DiskReliability.Errors(null)); Assert.Null(DiskReliability.Errors(-1));
    }

    [Fact]
    public void Failure_prediction_is_unknown_for_a_disk_the_driver_did_not_answer_for()
    {
        var rows = new[] { ("SCSI\\DISK&VEN_A&PROD_B\\4&1&0_0", false), ("SCSI\\DISK&VEN_C&PROD_D\\5&2&0_0", true) };
        Assert.False(DiskReliability.PredictFailure("SCSI\\DISK&VEN_A&PROD_B\\4&1&0", rows));
        Assert.True(DiskReliability.PredictFailure("scsi\\disk&ven_c&prod_d\\5&2&0", rows));          // not case sensitive
        Assert.Null(DiskReliability.PredictFailure("USBSTOR\\DISK&VEN_X\\1", rows));                 // no answer: unknown, not "healthy"
        Assert.Null(DiskReliability.PredictFailure(null, rows)); Assert.Null(DiskReliability.PredictFailure("", rows));
    }
}
