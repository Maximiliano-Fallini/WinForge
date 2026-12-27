using System.Threading.Tasks;

namespace WHPO.Core.Services.Interfaces;

/// <summary>
/// Automatización de planes de energía de Windows según el estado del equipo:
/// corriente alterna o batería, y en uso o inactivo. El switch y la preferencia
/// viven en settings; el vigilante solo corre mientras la automatización está
/// activada.
/// </summary>
public interface IPowerPlanAutomationService
{
    /// <summary>True si el usuario dejó la automatización activada.</summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Arranca el vigilante al iniciar la app si la automatización quedó activada
    /// en la sesión anterior. Si está apagada no hace nada.
    /// </summary>
    void StartIfEnabled();

    /// <summary>
    /// Activa o desactiva la automatización, persiste la preferencia y (al activar)
    /// aplica el plan que corresponde al estado actual. Devuelve false si no hay
    /// ningún plan de energía instalado con el que trabajar.
    /// </summary>
    Task<bool> SetEnabledAsync(bool enabled);
}
