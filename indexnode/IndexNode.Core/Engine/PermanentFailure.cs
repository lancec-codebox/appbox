namespace IndexNode;

/// <summary>A failure a retry cannot fix (its own file so the ghost-read code can be compiled without the engine: workers/deghost-wasm).</summary>
public sealed class PermanentFailure(string message) : Exception(message);
