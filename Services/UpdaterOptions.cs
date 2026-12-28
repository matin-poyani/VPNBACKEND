namespace VpnBackend.Services;

public sealed record UpdaterOptions
{
    public int SourceConcurrency { get; } = ReadInt("VPN_SOURCE_CONCURRENCY", 32, 1, 64);
    public int SourceTimeoutSeconds { get; } = ReadInt("VPN_SOURCE_TIMEOUT_SECONDS", 15, 1, 120);
    public int SourceMaxAttempts { get; } = ReadInt("VPN_SOURCE_MAX_ATTEMPTS", 2, 1, 5);
    public int SourceRetryBaseSeconds { get; } = ReadInt("VPN_SOURCE_RETRY_BASE_SECONDS", 2, 1, 300);
    public double MinimumSourceCoverage { get; } = ReadDouble("VPN_MIN_SOURCE_COVERAGE", 0.95, 0.5, 1.0);
    public int HealthCheckMaxNodes { get; } = ReadInt(
        "VPN_HEALTH_CHECK_MAX_NODES", int.MaxValue, 1, int.MaxValue);
    public int HealthConcurrency { get; } = ReadInt("VPN_HEALTH_CONCURRENCY", 32, 1, 64);
    public bool RuntimeOnlyHealthCheck { get; } = ReadBool(
        "VPN_RUNTIME_ONLY",
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VPN_RUNTIME_ONLY")) &&
        ReadBool("VPN_XRAY_ONLY", true));
    public bool DiagnosticSampleRun { get; } = ReadBool("VPN_DIAGNOSTIC_SAMPLE", false);
    public int GeoIpConcurrency { get; } = ReadInt("VPN_GEOIP_CONCURRENCY", 4, 1, 16);
    public int RunBudgetMinutes { get; } = ReadInt("VPN_RUN_BUDGET_MINUTES", 350, 1, 350);
    public double MinimumHealthyNodeRatio { get; } = ReadDouble("VPN_MIN_HEALTHY_NODE_RATIO", 0.5, 0.0, 1.0);

    private static int ReadInt(string name, int defaultValue, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be an integer between {minimum} and {maximum}.");

        return parsed;
    }

    private static double ReadDouble(string name, double defaultValue, double minimum, double maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) ||
            parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be a number between {minimum} and {maximum}.");

        return parsed;
    }

    private static bool ReadBool(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        if (!bool.TryParse(value, out var parsed))
            throw new InvalidOperationException($"{name} must be 'true' or 'false'.");
        return parsed;
    }
}
