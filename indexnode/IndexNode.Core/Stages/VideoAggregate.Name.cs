namespace IndexNode;

// Its own file so the ghost-read code (RestStore) can be compiled without the rest of the aggregate (workers/deghost-wasm).
public static partial class VideoAggregate
{
    /// <summary>True for the aggregate blob. Nexis never ghosts it (it is not cached locally and no reader may hydrate it): RestStore's ghost paths leave it alone.</summary>
    public static bool IsAggregate(string name) => name.EndsWith("data/videos.agg", StringComparison.Ordinal);
}
