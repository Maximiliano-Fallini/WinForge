using Microsoft.UI.Dispatching;
using WHPO.Core.Services.Interfaces;

namespace WHPO_UI;

/// <summary>Implementación de IUiDispatcher: captura el DispatcherQueue del hilo de UI.</summary>
public sealed class UiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue? _queue = DispatcherQueue.GetForCurrentThread();

    public bool HasThreadAccess => _queue?.HasThreadAccess ?? false;

    public bool TryEnqueue(Action action)
    {
        var queue = _queue;
        if (queue == null) return false;
        return queue.TryEnqueue(() => action());
    }
}
