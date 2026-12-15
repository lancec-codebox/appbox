namespace IndexNode;

public static class NetworkKeys
{
    /// <summary>`config set network.*`: validates and stores one key (an empty value clears it).</summary>
    public static void Set(NodeConfig file, string key, string val)
    {
        var c = file.Network ??= new();
        var v = val.Trim(); bool clear = v.Length == 0;
        int? Num(int min) { if (clear) return null; var n = int.Parse(v); if (n < min) throw new ArgumentException($"{key} must be {min} or more"); return n; }
        switch (key)
        {
            case "network.rotate-command": c.RotateCommand = clear ? null : v; break;
            case "network.rotate-timeout": c.RotateTimeoutSeconds = Num(1); break;
            case "network.bot-retry": c.BotRetrySeconds = Num(0); break;
            case "network.bot-park-after": c.BotParkAfter = Num(1); break;
            case "network.bot-park-window": c.BotParkWindowMinutes = Num(1); break;
            case "network.bot-park": c.BotParkMinutes = Num(1); break;
            case "network.bot-backoff": c.BotBackoffMinutes = Num(1); break;
            default: throw new ArgumentException("unknown network key (" + string.Join(", ", NetworkConfig.Keys) + ")");
        }
        if (c.RotateCommand == null && c.RotateTimeoutSeconds == null && c.BotRetrySeconds == null && c.BotParkAfter == null && c.BotParkWindowMinutes == null && c.BotParkMinutes == null && c.BotBackoffMinutes == null) file.Network = null;
    }

}
