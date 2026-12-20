namespace IndexNode;

// The two time helpers StoreMeter uses; the rest of Protocol.cs is not compiled into the module (same bodies as IndexNode.Core/Protocol.cs).
public static partial class Protocol
{
    public static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
    public static string NowUtc() => Utc(DateTimeOffset.UtcNow);
}
