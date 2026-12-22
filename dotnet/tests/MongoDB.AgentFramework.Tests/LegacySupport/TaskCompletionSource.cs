#if NETFRAMEWORK
// The non-generic TaskCompletionSource (.NET 5+), for the net472 test target (Windows only).

#pragma warning disable IDE0130 // Namespace does not match folder structure: the shim stands in for the BCL type.
namespace System.Threading.Tasks;

/// <summary>Represents the producer side of a <see cref="Task"/> unbound to a delegate.</summary>
internal sealed class TaskCompletionSource(TaskCreationOptions creationOptions)
{
    private readonly TaskCompletionSource<object?> _inner = new(creationOptions);

    public Task Task => _inner.Task;

    public void SetResult() => _inner.SetResult(null);
}
#endif
