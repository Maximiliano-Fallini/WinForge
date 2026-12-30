namespace WHPO.Core.Services.Interfaces;

/// <summary>
/// Permite a un componente ejecutar una acción en el hilo de UI de la app aunque
/// la llamada llegue desde un hilo de fondo (por ejemplo, un atajo global).
/// </summary>
public interface IUiDispatcher
{
    bool HasThreadAccess { get; }
    bool TryEnqueue(Action action);
}
