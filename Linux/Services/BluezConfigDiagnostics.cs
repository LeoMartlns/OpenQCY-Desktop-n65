namespace OpenQCY_Desktop.Linux.Services;

public sealed record BluezLeConfigStatus(
    bool ConfigFileFound,
    int? SupervisionTimeoutUnits,
    int EffectiveTimeoutMs,
    bool IsLowSupervisionTimeout);

public static class BluezConfigDiagnostics
{
    public const string DefaultMainConfPath = "/etc/bluetooth/main.conf";
    public const int LinuxDefaultSupervisionTimeoutUnits = 42; // 420 ms kernel default
    public const int RecommendedSupervisionTimeoutUnits = 400; // 4000 ms (matches Windows/Android)
    public const int MinimumStableSupervisionTimeoutMs = 2000;

    public static BluezLeConfigStatus InspectSystemConfig(string path = DefaultMainConfPath)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new BluezLeConfigStatus(
                    ConfigFileFound: false,
                    SupervisionTimeoutUnits: null,
                    EffectiveTimeoutMs: LinuxDefaultSupervisionTimeoutUnits * 10,
                    IsLowSupervisionTimeout: true);
            }

            return ParseMainConf(File.ReadAllText(path));
        }
        catch
        {
            return new BluezLeConfigStatus(
                ConfigFileFound: false,
                SupervisionTimeoutUnits: null,
                EffectiveTimeoutMs: LinuxDefaultSupervisionTimeoutUnits * 10,
                IsLowSupervisionTimeout: true);
        }
    }

    public static BluezLeConfigStatus ParseMainConf(string content)
    {
        string? currentSection = null;
        int? timeoutUnits = null;

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length >= 2)
            {
                currentSection = line[1..^1].Trim();
                continue;
            }

            if (!string.Equals(currentSection, "LE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = line[..equalsIndex].Trim();
            if (!string.Equals(key, "ConnectionSupervisionTimeout", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var valuePart = line[(equalsIndex + 1)..];
            var commentIndex = valuePart.IndexOfAny(['#', ';']);
            if (commentIndex >= 0)
            {
                valuePart = valuePart[..commentIndex];
            }

            if (int.TryParse(valuePart.Trim(), out var parsed) && parsed is >= 10 and <= 3200)
            {
                timeoutUnits = parsed;
            }
        }

        var effectiveMs = (timeoutUnits ?? LinuxDefaultSupervisionTimeoutUnits) * 10;
        return new BluezLeConfigStatus(
            ConfigFileFound: true,
            SupervisionTimeoutUnits: timeoutUnits,
            EffectiveTimeoutMs: effectiveMs,
            IsLowSupervisionTimeout: effectiveMs < MinimumStableSupervisionTimeoutMs);
    }
}
