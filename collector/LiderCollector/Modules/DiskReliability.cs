namespace LiderCollector.Modules;

/// <summary>
/// Disk reliability (SMART-like) values from the Storage Management provider (MSFT_StorageReliabilityCounter) and the failure prediction flag
/// (root\wmi MSStorageDriver_FailurePredictStatus). Pure functions: every value is validated here and anything implausible or not provided by the drive is null,
/// never 0 and never a guess (many drives, USB bridges and virtual disks report nothing).
/// </summary>
public static class DiskReliability
{
    /// <summary>Temperature in °C (Windows reports 0 for "not supported"); null outside 1..120.</summary>
    public static int? Temperature(long? raw) => raw is >= 1 and <= 120 ? (int)raw : null;

    /// <summary>Wear in percent of the rated life used (0 = new, 100 = rated life reached; some drives report 255 or nothing); null outside 0..100.</summary>
    public static int? Wear(long? raw) => raw is >= 0 and <= 100 ? (int)raw : null;

    /// <summary>Power-on hours; null when not provided or negative.</summary>
    public static long? PowerOnHours(long? raw) => raw is >= 0 and < 10_000_000 ? raw : null;

    /// <summary>Cumulative read / write error counters; null when not provided.</summary>
    public static long? Errors(long? raw) => raw is >= 0 ? raw : null;

    /// <summary>
    /// The drive's own failure prediction: true / false when the driver answered, null when it did not (never "false" for a disk that gave no answer).
    /// <paramref name="answers"/> are (InstanceName, PredictFailure) rows of the whole host; a row belongs to a disk when its instance name starts with the disk's PNP device id.
    /// </summary>
    public static bool? PredictFailure(string? pnpDeviceId, IEnumerable<(string Instance, bool Predict)> answers)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId)) return null;
        string id = pnpDeviceId.Trim();
        var mine = answers.Where(a => a.Instance.StartsWith(id, StringComparison.OrdinalIgnoreCase)).ToList();
        return mine.Count == 0 ? null : mine.Any(a => a.Predict);
    }
}
