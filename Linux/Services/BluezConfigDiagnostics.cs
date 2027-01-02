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
    public const string RecommendedFixCommand =
        "sudo python3 -c 'import os,re;exec(\"p=\\\"/etc/bluetooth/main.conf\\\"\\n" +
        "lines=open(p,encoding=\\\"utf-8\\\").read().splitlines() if os.path.exists(p) else []\\n" +
        "out,sec,done=[],None,False\\n" +
        "for l in lines:\\n" +
        " s=l.strip()\\n" +
        " if s.startswith(\\\"[\\\") and s.endswith(\\\"]\\\"):\\n" +
        "  if sec==\\\"le\\\" and not done: out.append(\\\"ConnectionSupervisionTimeout=400\\\"); done=True\\n" +
        "  sec=s[1:-1].strip().lower(); out.append(l)\\n" +
        " elif sec==\\\"le\\\" and re.match(\\\"^[#; \\\\t]*ConnectionSupervisionTimeout[ \\\\t]*=\\\",l,re.I):\\n" +
        "  if not done: out.append(\\\"ConnectionSupervisionTimeout=400\\\"); done=True\\n" +
        " else: out.append(l)\\n" +
        "if not done:\\n" +
        " if sec!=\\\"le\\\":\\n" +
        "  if out and out[-1].strip(): out.append(\\\"\\\")\\n" +
        "  out.append(\\\"[LE]\\\")\\n" +
        " out.append(\\\"ConnectionSupervisionTimeout=400\\\")\\n" +
        "os.makedirs(os.path.dirname(p),exist_ok=True)\\n" +
        "open(p,\\\"w\\\",encoding=\\\"utf-8\\\").write(chr(10).join(out)+chr(10))\")' && sudo systemctl restart bluetooth";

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
