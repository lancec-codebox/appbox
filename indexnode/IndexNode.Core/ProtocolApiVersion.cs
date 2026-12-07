namespace IndexNode;

// Its own file so the ghost-read code (RestStore) can be compiled without the rest of the protocol (workers/deghost-wasm).
public static partial class Protocol
{
    public const string ApiVersion = "2021-12-02";
}
