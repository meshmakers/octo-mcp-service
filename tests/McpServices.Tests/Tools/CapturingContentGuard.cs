using Meshmakers.Octo.Backend.McpServices.ContentGuard;

namespace McpServices.Tests.Tools;

/// <summary>
///     Wraps a real content guard and records every <see cref="ContentGuardContext" /> it is called with, so a test can
///     check what the guard would log as the caller (the client, never the subject).
/// </summary>
internal sealed class CapturingContentGuard(IContentGuard inner) : IContentGuard
{
    public List<ContentGuardContext> Contexts { get; } = [];

    public Task<ContentGuardResult> CheckAsync(ContentGuardContext context,
        IReadOnlyCollection<ContentGuardField> fields, CancellationToken cancellationToken = default)
    {
        Contexts.Add(context);
        return inner.CheckAsync(context, fields, cancellationToken);
    }
}
