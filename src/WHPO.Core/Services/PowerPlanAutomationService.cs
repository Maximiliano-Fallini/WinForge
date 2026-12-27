using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Cambia el plan de energía activo de Windows según la alimentación y la
/// inactividad, como la automatización de Quick CPU:
///   · Corriente alterna, en uso      → Alto rendimiento
///   · Corriente alterna, inactivo    → Equilibrado (tras 5 minutos sin actividad)
///   · Batería, en uso                → Equilibrado
///   · Batería, inactiva              → Economizador (tras 5 minutos sin actividad)
///
/// El plan se elige por GUID (no por nombre, que Windows traduce y el usuario
/// puede cambiar); si el plan ideal no está instalado se cae a Equilibrado.
/// El vigilante sondea cada 10 s con un PeriodicTimer y solo llama a powercfg
/// cuando cambia el estado, así que en régimen estable no ejecuta nada.
/// No pisa el Modo juego: mientras GameBoostService.IsActive es true se saltea
/// la evaluación y la retoma cuando la partida termina.
/// </summary>
public sealed class PowerPlanAutomationService : IPowerPlanAutomationService, IDisposable
{
    private const string LogTag = "Energía automática:";

    /// <summary>Clave de settings donde se recuerda si el switch quedó encendido.</summary>
    public const string SettingKey = "power.autoPlansBatteryIdle";

    // GUID de los planes oficiales de Windows (idénticos en cualquier idioma).
    private const string GuidHighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string GuidBalanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string GuidPowerSaver = "a1841308-3541-4fab-bc81-f71556f20b4a";

    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly ICpuPowerService _powerService;
    private readonly ISettingsService _settingsService;
    private readonly ILoggingService _loggingService;
    private readonly IGameBoostService? _gameBoostService;

    // Serializa las evaluaciones (bucle y activación desde la UI) y evita que
    // dos cambios de estado se pisen entre sí.
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly object _loopSync = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _lastStateKey = -1;
    private bool _disposed;

    public PowerPlanAutomationService(
        ICpuPowerService powerService,
        ISettingsService settingsService,
        ILoggingService loggingService,
        IGameBoostService? gameBoostService = null)
    {
        _powerService = powerService;
        _settingsService = settingsService;
        _loggingService = loggingService;
        _gameBoostService = gameBoostService;
    }

    public bool IsEnabled => _settingsService.Get(SettingKey, false);

    public void StartIfEnabled()
    {
        if (_disposed || !IsEnabled) return;
        _lastStateKey = -1;
        StartLoop(evaluateImmediately: true);
        _loggingService.LogInfo($"{LogTag} vigilante reanudado al iniciar");
    }

    public async Task<bool> SetEnabledAsync(bool enabled)
    {
        if (_disposed) return false;

        if (!enabled)
        {
            _settingsService.Set(SettingKey, false);
            _settingsService.Save();
            await StopLoopAsync().ConfigureAwait(false);
            _loggingService.LogInfo($"{LogTag} desactivada");
            return true;
        }

        // Sin planes instalados no hay nada que automatizar: mejor no dejar un
        // switch encendido que no hace nada.
        var plans = await Task.Run(() => _powerService.GetPowerPlans()).ConfigureAwait(false);
        if (plans.Count == 0)
        {
            _loggingService.LogWarning($"{LogTag} no hay planes de energía instalados; no se activa");
            return false;
        }

        _settingsService.Set(SettingKey, true);
        _settingsService.Save();

        // Aplica ya el plan del estado actual (así el combo de la card refleja
        // el cambio apenas se prende el switch) y después queda el sondeo.
        _lastStateKey = -1;
        await EvaluateAsync(CancellationToken.None).ConfigureAwait(false);
        StartLoop(evaluateImmediately: false);
        _loggingService.LogInfo($"{LogTag} activada");
        return true;
    }

    private void StartLoop(bool evaluateImmediately)
    {
        lock (_loopSync)
        {
            if (_disposed || _cts != null) return;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(evaluateImmediately, cts.Token));
        }
    }

    private async Task StopLoopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_loopSync)
        {
            cts = _cts;
            loop = _loopTask;
            _cts = null;
            _loopTask = null;
        }
        if (cts == null) return;

        try { cts.Cancel(); } catch { }
        try { if (loop != null) await loop.ConfigureAwait(false); } catch { }
        cts.Dispose();
        _lastStateKey = -1;
    }

    private async Task RunLoopAsync(bool evaluateImmediately, CancellationToken token)
    {
        if (!evaluateImmediately)
        {
            try { await Task.Delay(PollInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                await EvaluateAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"{LogTag} error evaluando el estado: {ex.Message}");
            }

            try { await Task.Delay(PollInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Lee el estado (alimentación + inactividad) y cambia el plan si el estado
    /// es distinto del último aplicado. Si no cambió no ejecuta powercfg.
    /// </summary>
    private async Task EvaluateAsync(CancellationToken token)
    {
        await _applyGate.WaitAsync(token).ConfigureAwait(false);
        int stateKey = -1;
        try
        {
            if (token.IsCancellationRequested || _disposed) return;
            if (!IsEnabled) return;

            // El Modo juego maneja su propio plan por partida: no lo pisamos.
            if (_gameBoostService?.IsActive == true) return;

            bool onBattery = IsOnBattery();
            bool idle = IsUserIdle();
            stateKey = (onBattery ? 1 : 0) | (idle ? 2 : 0);
            if (stateKey == _lastStateKey) return;

            var plans = await Task.Run(() => _powerService.GetPowerPlans(), token).ConfigureAwait(false);
            if (plans.Count == 0)
            {
                _lastStateKey = stateKey;
                _loggingService.LogWarning($"{LogTag} no hay planes de energía instalados");
                return;
            }

            var installed = new HashSet<string>(plans.Select(p => p.Guid), StringComparer.OrdinalIgnoreCase);

            string preferred = onBattery
                ? (idle ? GuidPowerSaver : GuidBalanced)
                : (idle ? GuidBalanced : GuidHighPerformance);

            string? target = installed.Contains(preferred) ? preferred
                : installed.Contains(GuidBalanced) ? GuidBalanced
                : installed.Contains(GuidHighPerformance) ? GuidHighPerformance
                : installed.Contains(GuidPowerSaver) ? GuidPowerSaver
                : null;

            if (target == null)
            {
                _lastStateKey = stateKey;
                _loggingService.LogWarning($"{LogTag} no hay un plan oficial utilizable; no se cambia el plan");
                return;
            }

            string activeGuid = await Task.Run(() => _powerService.GetActivePowerPlanGuid(), token).ConfigureAwait(false);
            if (string.Equals(activeGuid, target, StringComparison.OrdinalIgnoreCase))
            {
                _lastStateKey = stateKey;
                return;
            }

            var result = await _powerService.SetActivePowerPlanAsync(target).ConfigureAwait(false);
            _lastStateKey = stateKey;
            if (result.Success)
            {
                string name = plans.FirstOrDefault(p => string.Equals(p.Guid, target, StringComparison.OrdinalIgnoreCase))?.Name ?? target;
                _loggingService.LogInfo($"{LogTag} plan cambiado a «{name}» ({(onBattery ? "batería" : "corriente")}, {(idle ? "inactivo" : "en uso")})");
            }
            else
            {
                _loggingService.LogWarning($"{LogTag} no se pudo cambiar el plan a {target}: {result.Output}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (stateKey >= 0) _lastStateKey = stateKey;
            _loggingService.LogWarning($"{LogTag} error aplicando el plan: {ex.Message}");
        }
        finally
        {
            _applyGate.Release();
        }
    }

    // ====== Estado del sistema ======

    private static bool IsOnBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status)) return false;
            // ACLineStatus: 0 = batería, 1 = corriente alterna, 255 = desconocido.
            return status.ACLineStatus == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUserIdle()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return false;
            // TickCount y dwTime dan vueltas cada ~49 días; la resta sin signo
            // sigue siendo correcta mientras la inactividad sea menor a eso.
            uint idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
            return idleMs >= (uint)IdleThreshold.TotalMilliseconds;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancellationTokenSource? cts;
        lock (_loopSync)
        {
            cts = _cts;
            _cts = null;
            _loopTask = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { _applyGate.Dispose(); } catch { }
    }
}
