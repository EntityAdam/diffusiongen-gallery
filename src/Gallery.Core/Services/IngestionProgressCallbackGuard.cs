using System.Threading;

namespace Gallery.Core.Services;

internal static class IngestionProgressCallbackGuard
{
    private static readonly AsyncLocal<GuardScope?> currentScope = new();

    private sealed class GuardScope(string vaultRoot, GuardScope? parent)
    {
        internal string VaultRoot { get; } = vaultRoot;
        internal GuardScope? Parent { get; } = parent;
        internal int Active = 1;
    }

    internal static bool IsActive(string vaultRoot)
    {
        for (var guardScope = currentScope.Value; guardScope is not null; guardScope = guardScope.Parent)
        {
            if (Volatile.Read(ref guardScope.Active) != 0 && PathsEqual(guardScope.VaultRoot, vaultRoot)) return true;
        }
        return false;
    }

    internal static async Task RunAsync(string vaultRoot, Func<Task> callback)
    {
        var guardScope = Enter(vaultRoot);
        try { await callback(); }
        finally { Exit(guardScope); }
    }

    internal static void Run(string vaultRoot, Action callback)
    {
        var guardScope = Enter(vaultRoot);
        try { callback(); }
        finally { Exit(guardScope); }
    }

    internal static void ThrowIfActive(string operation, string vaultRoot)
    {
        if (IsActive(vaultRoot))
            throw new InvalidOperationException(
                $"Cannot {operation} from an ingestion progress callback. Wait for the import to finish first.");
    }

    private static GuardScope Enter(string vaultRoot)
    {
        var guardScope = new GuardScope(vaultRoot, currentScope.Value);
        currentScope.Value = guardScope;
        return guardScope;
    }

    private static void Exit(GuardScope guardScope)
    {
        Interlocked.Exchange(ref guardScope.Active, 0);
        currentScope.Value = guardScope.Parent;
    }

    private static bool PathsEqual(string left, string right) =>
        OperatingSystem.IsWindows()
            ? string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            : string.Equals(left, right, StringComparison.Ordinal);
}
