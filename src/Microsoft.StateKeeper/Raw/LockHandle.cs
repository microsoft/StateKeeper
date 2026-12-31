// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma warning disable CA1063, CA1816 // No need for full Dispose pattern since we know there are no subclasses with finalizers

namespace Microsoft.StateKeeper.Raw;

/// <summary>
/// Represents a held lock. Disposing the handle releases the lock.
/// </summary>
public abstract class LockHandle : IDisposable
{
    private const int DISPOSED = 1;
    private const int NOT_DISPOSED = 0;

    private int isDisposed = NOT_DISPOSED;

    private protected LockHandle()
    {
    }

    /// <summary>
    /// Releases the lock. Disposing the handle more than once has no further effect.
    /// </summary>
    public void Dispose()
    {
        // ensure the lock is only released once even if the handle is disposed multiple times
        if (Interlocked.Exchange(ref this.isDisposed, DISPOSED) == NOT_DISPOSED)
        {
            this.Release();
        }
    }

    /// <summary>
    /// Releases the held lock. Called at most once per handle.
    /// </summary>
    private protected abstract void Release();
}
